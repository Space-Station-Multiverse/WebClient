using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using SSMV.WebClient.Renderer;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Shared.GameObjects;
using Robust.Shared.Maths;
using Color = Robust.Shared.Maths.Color;

namespace Robust.Client.Graphics.Clyde
{
    /// <summary>
    ///     Browser render handle: an <see cref="IRenderHandle"/> for <see cref="ClydeWebGL"/> that
    ///     turns draw calls into WebGL2 commands (via <see cref="WebGlBridge"/>). This is a
    ///     functional subset of the desktop batching path: screen-space textured rectangles and
    ///     solid rectangles (which covers UI panels, buttons, sprites drawn directly and text
    ///     glyphs). Unsupported primitives fall through as no-ops with a one-time warning so the UI
    ///     render pass never crashes.
    /// </summary>
    internal sealed class WebRenderHandle : IRenderHandle
    {
        private readonly ClydeWebGL _clyde;

        public WebRenderHandle(ClydeWebGL clyde)
        {
            _clyde = clyde;
            DrawingHandleScreen = new WebDrawingHandleScreen(clyde, clyde.WhiteTexture, this);
            DrawingHandleWorld = new WebDrawingHandleWorld(clyde, clyde.WhiteTexture, this);
        }

        public DrawingHandleScreen DrawingHandleScreen { get; }
        public DrawingHandleWorld DrawingHandleWorld { get; }

        public void RenderInRenderTarget(IRenderTarget target, Action a, Color? clearColor)
        {
            if (target is not IRenderTexture)
            {
                a();
                return;
            }

            // CreateRenderTarget currently returns a texture without a browser framebuffer. Cache-
            // building callbacks still need to run, but their masks must never draw to the canvas.
            // In particular, GridStencilSystem's white tile mask used to overwrite the floor when
            // movement refreshed it. Restore drawing state as the desktop's target scope does.
            var screen = DrawingHandleScreen;
            var world = (WebDrawingHandleWorld)DrawingHandleWorld;
            var screenTransform = screen.GetTransform();
            var worldTransform = world.GetTransform();
            var worldProjection = world.GetBaseTransform();
            var screenShader = screen.GetShader();
            var worldShader = world.GetShader();
            var unshaded = world.Unshaded;
            var screenModulate = screen.Modulate;
            var worldModulate = world.Modulate;
            var uiTransform = _clyde.UiTransform;
            var scissor = _clyde.Scissor;

            WebGlBridge.DiscardRenderCommands(() =>
            {
                try
                {
                    // Target callbacks use pixel-space transforms, not the main world projection.
                    world.SetBaseTransform(Matrix3x2.Identity);
                    a();
                }
                finally
                {
                    screen.SetTransform(screenTransform);
                    world.SetTransform(worldTransform);
                    world.SetBaseTransform(worldProjection);
                    screen.UseShader(screenShader);
                    world.UseShader(worldShader);
                    world.Unshaded = unshaded;
                    screen.Modulate = screenModulate;
                    world.Modulate = worldModulate;
                    _clyde.SetUiTransform(uiTransform);
                    _clyde.SetScissor(scissor);
                }
            });
        }

        public void SetScissor(UIBox2i? scissorBox)
        {
            _clyde.SetScissor(scissorBox);
        }

        public void DrawEntity(
            EntityUid entity,
            Vector2 position,
            Vector2 scale,
            Angle? worldRot,
            Angle eyeRotation = default,
            Direction? overrideDirection = null,
            SpriteComponent? sprite = null,
            TransformComponent? xform = null,
            SharedTransformSystem? xformSystem = null,
            IReadOnlyList<SpriteComponent.PostShaderEntry>? postShaders = null)
        {
            _clyde.DrawEntityScreen(entity, position, scale, worldRot, eyeRotation, overrideDirection, sprite, xform,
                xformSystem);
        }
    }

    internal sealed class WebDrawingHandleScreen : DrawingHandleScreen
    {
        private readonly ClydeWebGL _clyde;
        private readonly WebRenderHandle _renderHandle;
        private Matrix3x2 _transform = Matrix3x2.Identity;
        private ShaderInstance? _shader;

        public WebDrawingHandleScreen(ClydeWebGL clyde, Texture white, WebRenderHandle renderHandle) : base(white)
        {
            _clyde = clyde;
            _renderHandle = renderHandle;
        }

        public override void SetTransform(in Matrix3x2 matrix)
        {
            _transform = matrix;
            // SpriteView.Draw uses RenderHandle.DrawEntity (not the screen handle directly), so the
            // control transform has to be visible to the pseudo-world screen-sprite path too.
            _clyde.SetUiTransform(matrix);
        }

        public override Matrix3x2 GetTransform()
        {
            return _transform;
        }

        public override void UseShader(ShaderInstance? shader)
        {
            _shader = shader;
        }

        public override ShaderInstance? GetShader()
        {
            return _shader;
        }

        private Vector2 Transform(Vector2 p)
        {
            return Vector2.Transform(p, _transform);
        }

        public override void DrawRect(UIBox2 rect, Color color, bool filled = true)
        {
            color *= Modulate;
            var a = Transform(rect.TopLeft);
            var b = Transform(rect.TopRight);
            var c = Transform(rect.BottomRight);
            var d = Transform(rect.BottomLeft);

            if (filled)
            {
                // Corners MUST be passed in the engine's "Z" order (TL,TR,BL,BR — p0-p1 / p2-p3 the
                // two parallel edges) because the JS renderer triangulates (p0,p1,p2)(p1,p3,p2).
                // Passing the sequential order (TL,TR,BR,BL) here turned every translucent
                // StyleBoxFlat fill (scrollbar track/grabber) into a bowtie: a wedge hole on one
                // side and a double-blended wedge on the other (the "pyramid" UI artifact).
                _clyde.EmitScreenRect(a, b, d, c, color);
                return;
            }

            // Outlined: draw 4 thin quads.
            const float t = 1f;
            _clyde.EmitScreenRect(a, b, a + new Vector2(0, t), b + new Vector2(0, t), color);
            _clyde.EmitScreenRect(c, d, c + new Vector2(0, -t), d + new Vector2(0, -t), color);
            _clyde.EmitScreenRect(a, d, a + new Vector2(t, 0), d + new Vector2(t, 0), color);
            _clyde.EmitScreenRect(b, c, b + new Vector2(-t, 0), c + new Vector2(-t, 0), color);
        }

        public override void DrawTextureRectRegion(Texture texture, UIBox2 rect, UIBox2? subRegion = null, Color? modulate = null)
        {
            if (!_clyde.TryResolveTexture(texture, subRegion, false, out var texId, out var u0, out var v0, out var u1, out var v1))
                return;

            var color = (modulate ?? Color.White) * Modulate;
            var a = Transform(rect.TopLeft);
            var b = Transform(rect.TopRight);
            var c = Transform(rect.BottomRight);
            var d = Transform(rect.BottomLeft);
            _clyde.EmitScreenTexQuad(a, b, d, c, u0, v0, u1, v1, texId, color);
        }

        public override void DrawCircle(Vector2 position, float radius, Color color, bool filled = true)
        {
            color *= Modulate;
            const int segments = 24;
            Span<Vector2> hex = stackalloc Vector2[segments];
            for (var i = 0; i < segments; i++)
            {
                var ang = MathF.Tau * i / segments;
                hex[i] = position + new Vector2(MathF.Cos(ang), MathF.Sin(ang)) * radius;
            }

            // Fan of triangles through the origin.
            for (var i = 1; i < segments - 1; i++)
            {
                var a = Transform(position);
                var b = Transform(hex[i]);
                var cc = Transform(hex[i + 1]);
                if (filled)
                {
                    _clyde.EmitScreenRect(a, b, cc, cc, color);
                }
                else
                {
                    _clyde.EmitScreenRect(b, cc, b + new Vector2(0.8f), cc + new Vector2(0.8f), color);
                }
            }
        }

        public override void DrawLine(Vector2 from, Vector2 to, Color color)
        {
            color *= Modulate;
            var a = Transform(from);
            var b = Transform(to);
            _clyde.EmitScreenLine(a, b, color, 1f);
        }

        public override void RenderInRenderTarget(IRenderTarget target, Action a, Color? clearColor)
        {
            _renderHandle.RenderInRenderTarget(target, a, clearColor);
        }

        public override void DrawEntity(
            EntityUid entity,
            Vector2 position,
            Vector2 scale,
            Angle? worldRot,
            Angle eyeRotation = default,
            Direction? overrideDirection = null,
            SpriteComponent? sprite = null,
            TransformComponent? xform = null,
            SharedTransformSystem? xformSystem = null)
        {
            _clyde.DrawEntityScreen(entity, position, scale, worldRot, eyeRotation, overrideDirection, sprite, xform,
                xformSystem);
        }

        public override void DrawPrimitives(DrawPrimitiveTopology primitiveTopology, Texture texture,
            ReadOnlySpan<DrawVertexUV2DColor> vertices)
        {
            if (!_clyde.TryGetTextureId(texture, out var texId))
                return;
            DrawPrims(primitiveTopology, texId, vertices, null);
        }

        public override void DrawPrimitives(DrawPrimitiveTopology primitiveTopology, Texture texture,
            ReadOnlySpan<ushort> indices, ReadOnlySpan<DrawVertexUV2DColor> vertices)
        {
            if (!_clyde.TryGetTextureId(texture, out var texId))
                return;

            Span<DrawVertexUV2DColor> tmp = indices.Length <= 16
                ? stackalloc DrawVertexUV2DColor[indices.Length]
                : new DrawVertexUV2DColor[indices.Length];
            for (var i = 0; i < indices.Length; i++)
                tmp[i] = vertices[indices[i]];

            DrawPrims(primitiveTopology, texId, tmp, null);
        }

        private void DrawPrims(DrawPrimitiveTopology topology, int texId, ReadOnlySpan<DrawVertexUV2DColor> verts, Color? forceColor)
        {
            if (verts.Length < 3)
                return;

            switch (topology)
            {
                case DrawPrimitiveTopology.TriangleList:
                    for (var i = 0; i + 2 < verts.Length; i += 3)
                        EmitTri(texId, verts[i], verts[i + 1], verts[i + 2]);
                    break;
                case DrawPrimitiveTopology.TriangleStrip:
                {
                    var flip = false;
                    for (var i = 0; i + 2 < verts.Length; i++, flip = !flip)
                    {
                        if (flip)
                            EmitTri(texId, verts[i], verts[i + 2], verts[i + 1]);
                        else
                            EmitTri(texId, verts[i], verts[i + 1], verts[i + 2]);
                    }

                    break;
                }
                default:
                    break;
            }
        }

        private void EmitTri(int texId, DrawVertexUV2DColor v0, DrawVertexUV2DColor v1, DrawVertexUV2DColor v2)
        {
            var a = Transform(v0.Position);
            var b = Transform(v1.Position);
            var c = Transform(v2.Position);
            _clyde.EmitScreenTri(texId, a, b, c, v0.UV, v1.UV, v2.UV, v0.Color);
        }
    }

    internal sealed class WebDrawingHandleWorld : DrawingHandleWorld
    {
        private readonly ClydeWebGL _clyde;
        private readonly WebRenderHandle _renderHandle;

        // World-space projection is handled by ClydeWebGL.Render around viewports; per-draw we
        // only need the current transform.
        private Matrix3x2 _transform = Matrix3x2.Identity;

        // Shader use is a no-op for pixels (web shaders aren't implemented), but content uses a
        // shader instance as the "unshaded" marker (e.g. StatusIconOverlay). Track it so those draws
        // bypass the lightmap via the engine's negative-modulation convention.
        private ShaderInstance? _shader;
        private bool _unshaded;

        // World -> absolute-screen-pixel projection (set once per world render pass). Composed with
        // the model transform so game code can draw in world units (meters) while the emitted
        // commands land at real screen pixels.
        private Matrix3x2 _baseTransform = Matrix3x2.Identity;

        // Cached _transform * _baseTransform. The engine draws a quad as 4 corner Transforms with an
        // unchanged (transform, baseTransform) pair; recomputing the product on every corner was a
        // pure 4x waste on the wasm-hot entity path (SpriteSystem emits ~600 quads/frame).
        private Matrix3x2 _composite = Matrix3x2.Identity;

        public WebDrawingHandleWorld(ClydeWebGL clyde, Texture white, WebRenderHandle renderHandle) : base(white)
        {
            _clyde = clyde;
            _renderHandle = renderHandle;
        }

        public void SetBaseTransform(in Matrix3x2 matrix)
        {
            _baseTransform = matrix;
            _composite = _transform * _baseTransform;
        }

        public Matrix3x2 GetBaseTransform()
        {
            return _baseTransform;
        }

        public override void SetTransform(in Matrix3x2 matrix)
        {
            _transform = matrix;
            _composite = _transform * _baseTransform;
        }

        public override Matrix3x2 GetTransform()
        {
            return _transform;
        }

        public override void UseShader(ShaderInstance? shader)
        {
            _shader = shader;
            _unshaded = shader != null;
        }

        public override ShaderInstance? GetShader()
        {
            return _shader;
        }

        internal bool Unshaded
        {
            get => _unshaded;
            set => _unshaded = value;
        }

        private Color ApplyUnshaded(Color color)
        {
            // Don't double-encode: SpriteSystem already passes -1 - color for UnShaded layers, and a
            // shader-use marker may be set at the same time. Leaving an already-negative colour alone
            // preserves the "ignore lighting" marker for the JS shader.
            if (!_unshaded || color.R < 0f)
                return color;

            // Mirrors base-default.frag: negative modulation encodes "ignore lighting".
            return new Color(-1f - color.R, -1f - color.G, -1f - color.B, -1f - color.A);
        }

        private Color TextureColor(Color? modulate)
        {
            var tint = modulate ?? Color.White;
            var handleTint = Modulate;
            // Keep this conversion scalar. The browser runtime's SIMD Color/Vector4 bitcast can
            // alias the result with the temporary Vector2s used for projection, replacing R/G with
            // a pointer and screen Y (bright-green sprites after the render path warms up).
            return ApplyUnshaded(new Color(tint.R * handleTint.R, tint.G * handleTint.G,
                tint.B * handleTint.B, tint.A * handleTint.A));
        }

        public override void DrawRect(Box2 rect, Color color, bool filled = true)
        {
            // Emulated shader draws: the DamageOverlay fills the world AABB with Color.White while
            // a GradientCircleMask shader computes the actual red/oxygen/crit vignette. The old
            // behaviour ignored the shader entirely and drew the raw white rect (the fullscreen
            // white/blue flash when hurt). Emit the mask parameters instead and let the browser
            // shader produce the vignette.
            if (_shader is ClydeWebGL.WebShaderInstance { ShaderName: { } shaderName } shaderInstance &&
                shaderName.EndsWith("gradient_circle_mask.swsl", StringComparison.Ordinal))
            {
                EmitGradientCircleMask(rect, shaderInstance);
                return;
            }

            color *= Modulate;
            var a = Transform(rect.TopLeft);
            var b = Transform(rect.TopRight);
            var c = Transform(rect.BottomRight);
            var d = Transform(rect.BottomLeft);
            if (filled)
            {
                _clyde.EmitWorldRect(a, b, d, c, color);
            }
            else
            {
                _clyde.EmitWorldRect(a, b, a + new Vector2(0.02f), b + new Vector2(0.02f), color);
                _clyde.EmitWorldRect(c, d, c + new Vector2(-0.02f), d + new Vector2(-0.02f), color);
                _clyde.EmitWorldRect(a, d, a + new Vector2(0.02f, 0), d + new Vector2(0.02f, 0), color);
                _clyde.EmitWorldRect(b, c, b + new Vector2(-0.02f, 0), c + new Vector2(-0.02f, 0), color);
            }
        }

        public override void DrawRects(ReadOnlySpan<WorldRect> rects)
        {
            foreach (var r in rects)
                DrawRect(r.Rect, r.Color, true);
        }

        /// <summary>
        /// Emits the GradientCircleMask effect (mirror of
        /// Resources/Textures/Shaders/gradient_circle_mask.swsl) for one full rect draw. The mask
        /// is screen-space: distance from the render-target centre selects between transparent
        /// (inside inner circle) and the mask colour at darknessAlphaOuter (outside outer circle),
        /// with a linear alpha gradient in between.
        /// </summary>
        private void EmitGradientCircleMask(Box2 rect, ClydeWebGL.WebShaderInstance shader)
        {
            var a = Transform(rect.TopLeft);
            var b = Transform(rect.TopRight);
            var c = Transform(rect.BottomRight);
            var d = Transform(rect.BottomLeft);

            shader.TryGetColor("color", out var color);
            shader.TryGetFloat("time", out var time);
            shader.TryGetFloat("innerCircleRadius", out var innerRadius);
            shader.TryGetFloat("innerCircleMaxRadius", out var innerMaxRadius);
            shader.TryGetFloat("outerCircleRadius", out var outerRadius);
            shader.TryGetFloat("outerCircleMaxRadius", out var outerMaxRadius);
            if (!shader.TryGetFloat("darknessAlphaOuter", out var alphaOuter))
                alphaOuter = 1f;

            // A pending world texture batch must draw before this effect (stream order), and the
            // effect itself must never be multiplied by the world lightmap (it is an immediate GL
            // draw on the JS side, outside the batched tex program).
            // NOTE: (a,b,d,c) — corners MUST go to the JS in the engine's "Z" order
            // (TL,TR,BL,BR — p0-p1 / p2-p3 the two parallel edges); the JS triangulates
            // (p0,p1,p2)(p1,p3,p2). Passing the sequential order here rendered only 3/4 of the
            // vignette: the left wedge triangle was missing (same bowtie artifact as the
            // scrollbar fills).
            SSMV.WebClient.Renderer.WebGlBridge.FlushWorldBatch();
            WebGlBridge.CmdCmask(
                _clyde.Px(a.X), _clyde.Py(a.Y),
                _clyde.Px(b.X), _clyde.Py(b.Y),
                _clyde.Px(d.X), _clyde.Py(d.Y),
                _clyde.Px(c.X), _clyde.Py(c.Y),
                color.X, color.Y, color.Z,
                time, innerRadius, innerMaxRadius, outerRadius, outerMaxRadius, alphaOuter);
        }

        public override void DrawRectsUnmodulated(ReadOnlySpan<WorldRect> rects)
        {
            foreach (var r in rects)
            {
                var a = Transform(r.Rect.TopLeft);
                var b = Transform(r.Rect.TopRight);
                var c = Transform(r.Rect.BottomRight);
                var d = Transform(r.Rect.BottomLeft);
                _clyde.EmitWorldRect(a, b, d, c, r.Color);
            }
        }

        public override void DrawRect(in Box2Rotated rect, Color color, bool filled = true)
        {
            color *= Modulate;
            var pts = new[] { rect.BottomLeft, rect.TopLeft, rect.TopRight, rect.BottomRight };
            var a = Transform(pts[0]);
            var b = Transform(pts[1]);
            var c = Transform(pts[2]);
            var d = Transform(pts[3]);
            _clyde.EmitWorldRect(a, b, d, c, color);
        }

        public override void DrawTextureRectRegion(Texture texture, Box2 quad, Color? modulate = null, UIBox2? subRegion = null)
        {
            if (!_clyde.TryResolveTexture(texture, subRegion, true, out var texId, out var u0, out var v0, out var u1, out var v1))
                return;
            var color = TextureColor(modulate);
            var a = Transform(quad.TopLeft);
            var b = Transform(quad.TopRight);
            var c = Transform(quad.BottomRight);
            var d = Transform(quad.BottomLeft);
            _clyde.EmitWorldTexQuad(a, b, d, c, u0, v0, u1, v1, texId, color);
        }

        public override void DrawTextureRectRegion(Texture texture, in Box2Rotated quad, Color? modulate = null, UIBox2? subRegion = null)
        {
            // Corners must match the desktop (Clyde.RenderHandle.DrawTextureRectRegion(Box2Rotated)):
            // world BL->image BL, BR->image BR, TL->image TL, TR->image TR. EmitWorldTexQuad maps
            // (a,b,c,d)->(u0,v0)/(u1,v0)/(u0,v1)/(u1,v1) = img TL/TR/BL/BR (v0=n.Top=img top), so
            // pass (TL,TR,BL,BR) as (a,b,c,d).
            var tl = Transform(quad.TopLeft);
            var tr = Transform(quad.TopRight);
            var bl = Transform(quad.BottomLeft);
            var br = Transform(quad.BottomRight);
            if (!_clyde.TryResolveTexture(texture, subRegion, true, out var texId, out var u0, out var v0, out var u1, out var v1))
                return;
            var color = TextureColor(modulate);
            _clyde.EmitWorldTexQuad(tl, tr, bl, br, u0, v0, u1, v1, texId, color);
        }

        public override void DrawTextureRects(Texture texture, ReadOnlySpan<WorldTextureRect> rects)
        {
            foreach (var r in rects)
                DrawTextureRectRegion(texture, r.Quad, r.Modulate, null);
        }

        public override void DrawTextureRectsUnmodulated(Texture texture, ReadOnlySpan<WorldTextureRect> rects)
        {
            DrawTextureRects(texture, rects);
        }

        public override void RenderSpritePostShaders(
            Entity<SpriteComponent> sprite,
            IReadOnlyList<SpriteComponent.PostShaderEntry> postShaders,
            Angle eyeRotation,
            Angle worldRotation,
            Vector2 worldPosition,
            Direction? overrideDirection)
        {
            _clyde.DrawSpritePost(sprite, eyeRotation, worldRotation, worldPosition, overrideDirection);
        }

        public override void DrawCircle(Vector2 position, float radius, Color color, bool filled = true)
        {
            color *= Modulate;
            var segments = filled ? 24 : 32;
            Span<Vector2> hex = stackalloc Vector2[segments];
            for (var i = 0; i < segments; i++)
            {
                var ang = MathF.Tau * i / segments;
                hex[i] = position + new Vector2(MathF.Cos(ang), MathF.Sin(ang)) * radius;
            }

            for (var i = 1; i < hex.Length - 1; i++)
            {
                var a = Transform(position);
                var b = Transform(hex[i]);
                var c = Transform(hex[i + 1]);
                _clyde.EmitWorldRect(a, b, c, c, color);
            }
        }

        public override void DrawLine(Vector2 from, Vector2 to, Color color)
        {
            color *= Modulate;
            var a = Transform(from);
            var b = Transform(to);
            _clyde.EmitWorldLine(a, b, color);
        }

        public override void RenderInRenderTarget(IRenderTarget target, Action a, Color? clearColor)
        {
            _renderHandle.RenderInRenderTarget(target, a, clearColor);
        }

        public override void DrawPrimitives(DrawPrimitiveTopology primitiveTopology, Texture texture,
            ReadOnlySpan<DrawVertexUV2DColor> vertices)
        {
            // World primitives are uncommon for the spike.
        }

        public override void DrawPrimitives(DrawPrimitiveTopology primitiveTopology, Texture texture,
            ReadOnlySpan<ushort> indices, ReadOnlySpan<DrawVertexUV2DColor> vertices)
        {
        }

        private Vector2 Transform(Vector2 p)
        {
            // Model transform (world units, set by game code) followed by the world->pixel
            // projection; row-vector convention: p * (_transform * _baseTransform).
            return Vector2.Transform(p, _composite);
        }
    }
}
