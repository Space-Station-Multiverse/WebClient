// SSMV Web Client — WebGL2 bridge (batched rendering + per-pixel light FBO)
// Extended bridge: solid quads (original) plus *textured* quads (with source UV + modulate),
// scissor clip, real texture creation/update, and a browser-canvas glyph rasterizer so game
// text can be drawn. The C# half lives in WebClient/Renderer/*.cs.
//
// RENDER PIPELINE (per-frame):
//   * All geometry is accumulated into persistent vertex buffers and only drawn in BATChES (one
//     gl.drawArrays per texture/program run, plus one per state break and one at the end of the
//     stream). The previous model issued one draw call + one fresh VBO bufferData per quad, which
//     made a single room cost tens of thousands of GL calls and VBO reallocations on the CPU. This
//     is the "render the whole game through WebGL without the software bottleneck" change.
//   * Lighting is PER-PIXEL via an offscreen framebuffer (the "light FBO"), matching the desktop's
//     ambient + additive light-buffer approach (minus occluders/FOV for now): the world span is
//     bracketed by an ambient colour + list of lights sent from C#, then lightbegin renders the
//     light pass into the FBO (ambient clear + additive radial light quads), and every textured
//     world draw in the span multiplies its sampled pixel by the lightmap. UI draws outside the
//     span stay unlit. If the FBO cannot be created, lighting falls back to the C# per-object tint
//     (the renderer continues, fully bright).
//
// The per-frame command stream is BINARY (opcode byte + float32 LE args), marshalled by Blazor as
// a Uint8Array. The previous JSON text stream could transiently exhaust the wasm heap while
// building/escaping the giant per-frame string (System.OutOfMemoryException in FlushAsync).
// Opcodes (MUST stay in lockstep with WebGlBridge.cs OpcodeFor):
//   1 "sc"   clearColor            (4 floats)
//   2 "cl"   clear                 (0)
//   3 "quad" solid quad            (8 floats: x,y,scale,rot,r,g,b,a)
//   4 "tex"  textured quad         (13 floats: id,x,y,scale,rot,u0,v0,u1,v1,r,g,b,a)
//   5 "tq"   textured quad corners (21 floats: id, 8 corners, 8 uvs, 4 color)
//   6 "rq"   solid quad corners    (12 floats: 8 corners, 4 color)
//   7 "scissor"  enable scissor    (4 floats: x,y,w,h)
//   8 "noscissor" disable scissor  (0)
//   9 "ambient"   light FBO ambient clear colour (3 floats: r,g,b)
//  10 "light"     one additive point light, screen-space (7 floats: ndcX,ndcY,radiusPx,r,g,b,falloff)
//  11 "lightbegin" start lit span: render the light FBO + apply light multiply to following draws
//  12 "lightend"   end the lit span
//  17 "csb"     batched textured world quads (var-length) — the C# side accumulates contiguous
//               same-texture runs of world quads and sends each run as ONE command instead of one
//               "tq" per quad; this appends into the shared tex run (instanced world pass).

(function () {
    "use strict";

    let gl = null;
    let canvas = null;
    let started = false;
    let rafId = null;
    let solidProgram = null;
    let texProgram = null;
    let lightProgram = null;
    let shadowProgram = null;
    let blurProgram = null;
    let cmaskProgram = null;
    const textures = {};   // id -> { tex, w, h }
    let nextTexId = 1;
    let frameCount = 0;
    // Texture operations issued before the WebGL context exists are queued and applied once init()
    // succeeds. This lets engine boot create textures before the canvas is initialized.
    const pendingTexOps = [];

    // Uniform locations (cached at program build; getUniformLocation per call is slow).
    let uTexLoc = null, uLightOnLoc = null, uLightTexLoc = null, uScreenSizeLoc = null;
    let uLightColorLoc = null, uLightFalloffLoc = null, uLightRangeLoc = null, uLightCurveLoc = null;
    let uBlurTexLoc = null, uBlurTexelLoc = null, uBlurDirLoc = null;
    let uMaskTexLoc = null, uMaskOnLoc = null, uMaskRotLoc = null;
    let uCmaskColorLoc = null, uCmaskTimeLoc = null, uCmaskInnerLoc = null, uCmaskInnerMaxLoc = null;
    let uCmaskOuterLoc = null, uCmaskOuterMaxLoc = null, uCmaskAlphaOuterLoc = null, uCmaskScreenSizeLoc = null;

    // ---- batching state ----
    // Interleaved vertex arrays. solid: [x,y,r,g,b,a] (6/vert). tex: [x,y,u,v,r,g,b,a] (8/vert).
    // Each quad is triangulated to 6 vertices (2 triangles) so quads can share one draw call.
    let solidVerts = new Float32Array(1 << 16);
    let solidVertsCount = 0;
    let texVerts = new Float32Array(1 << 16);
    let texVertsCount = 0;
    let batchKind = null;        // 'solid' | 'tex' | null
    let batchTexId = 0;          // texture id of the current tex run
    let litActive = false;       // true inside a lightbegin..lightend span (FBO lighting applied)
    let lightReady = false;      // light FBO created OK
    let lightFbo = null, lightTex = null, lightStencil = null;
    // Second colour target used for the separable soft-shadow blur (A -> B -> A).
    let lightBlurFbo = null, lightBlurTex = null;

    // pending light span data (sent before lightbegin)
    let pendingAmbient = [1, 1, 1];
    let pendingLights = [];      // {nx,ny,rad,r,g,b,falloff,castShadows}
    let pendingOccluders = [];   // array of polygons, each an array of [x,y] (screen NDC)

    const solidVertSrc = `#version 300 es
        layout(location = 0) in vec2 aPos;
        layout(location = 1) in vec4 aColor;
        out vec4 vColor;
        void main() {
            gl_Position = vec4(aPos, 0.0, 1.0);
            vColor = aColor;
        }`;

    const solidFragSrc = `#version 300 es
        precision highp float;
        in vec4 vColor;
        out vec4 fragColor;
        void main() { fragColor = vColor; }`;

    const texVertSrc = `#version 300 es
        layout(location = 0) in vec2 aPos;
        layout(location = 1) in vec2 aTexCoord;
        layout(location = 2) in vec4 aColor;
        out vec2 vTexCoord;
        out vec4 vColor;
        void main() {
            gl_Position = vec4(aPos, 0.0, 1.0);
            vTexCoord = aTexCoord;
            vColor = aColor;
        }`;

    const texFragSrc = `#version 300 es
        precision highp float;
        uniform sampler2D uTex;
        uniform int uLightOn;
        uniform sampler2D uLightTex;
        uniform vec2 uScreenSize;
        in vec2 vTexCoord;
        in vec4 vColor;
        out vec4 fragColor;
        void main() {
            vec4 t = texture(uTex, vTexCoord);
            vec3 light = vec3(1.0);
            if (uLightOn == 1) {
                vec2 luv = gl_FragCoord.xy / uScreenSize;
                light = texture(uLightTex, luv).rgb;
            }
            // Negative modulation is the engine's "unshaded" marker (base-default.frag). Bright /
            // emissive sprite layers (PoweredLight lens, locker status pixel, etc.) arrive as
            // -1 - color; recover the colour and bypass the lightmap.
            vec4 mod = vColor;
            if (vColor.r < 0.0) {
                mod = -1.0 - vColor;
                light = vec3(1.0);
            }
            fragColor = vec4(t.rgb * mod.rgb * light, t.a * mod.a);
        }`;

    const lightGradVertSrc = `#version 300 es
        layout(location = 0) in vec2 aPos;
        layout(location = 1) in vec2 aLocal;
        out vec2 vLocal;
        void main() {
            gl_Position = vec4(aPos, 0.0, 1.0);
            vLocal = aLocal;
        }`;

    const lightGradFragSrc = `#version 300 es
        precision highp float;
        in vec2 vLocal;                       // -1..1 across the light quad
        uniform vec4 uColor;                  // colour * energy
        uniform float uFalloff;
        uniform float uRange;                 // world-space light radius
        uniform float uCurve;
        uniform sampler2D uMaskTex;
        uniform int uMaskOn;
        uniform float uMaskRot;
        out vec4 fragColor;
        void main() {
            // Mirrors Resources/Shaders/Internal/light_shared.swsl (LIGHTING_HEIGHT = 1):
            //   s = clamp(sqrt(dist^2 + 1) / range, 0, 1)
            //   curve = mix(s, s^2, curveFactor)
            //   att = clamp(((1 - s^2)^2) / (1 + falloff * curve), 0, 1)
            // The quad half-width equals the light radius, so |vLocal| * range is world distance.
            if (uRange <= 0.0) {
                fragColor = vec4(0.0);
                return;
            }
            vec2 diff = vLocal * uRange;
            float sqrDist = dot(diff, diff) + 1.0;
            float s = clamp(sqrt(sqrDist) / uRange, 0.0, 1.0);
            float s2 = s * s;
            float curve = mix(s, s2, clamp(uCurve, 0.0, 1.0));
            float att = clamp(((1.0 - s2) * (1.0 - s2)) / (1.0 + uFalloff * curve), 0.0, 1.0);

            // Point-light mask (cones, emergency/rotating lights, etc.). The desktop applies the
            // mask texture as the light quad's main texture; sample it in the quad's rotated local
            // space so the masked light doesn't flood the entire room.
            if (uMaskOn == 1) {
                float c = cos(uMaskRot);
                float sn = sin(uMaskRot);
                vec2 ml = vec2(c * vLocal.x - sn * vLocal.y, sn * vLocal.x + c * vLocal.y);
                att *= texture(uMaskTex, ml * 0.5 + 0.5).r;
            }

            fragColor = vec4(uColor.rgb * att, uColor.a * att);
        }`;

    // Shadow-volume geometry: positions only; written with the colour mask off (stencil only).
    // Separable Gaussian blur for the lightmap. The desktop's VSM shadow path has soft penumbrae;
    // the web stencil shadow volumes are binary, so a small blur restores the soft light/shadow edges
    // instead of the hard aliased walls produced by the stencil mask.
    const blurVertSrc = `#version 300 es
        layout(location = 0) in vec2 aPos;
        layout(location = 1) in vec2 aUv;
        out vec2 vUv;
        void main() {
            gl_Position = vec4(aPos, 0.0, 1.0);
            vUv = aUv;
        }`;

    const blurFragSrc = `#version 300 es
        precision highp float;
        uniform sampler2D uTex;
        uniform vec2 uTexel;
        uniform vec2 uDir;
        in vec2 vUv;
        out vec4 fragColor;
        void main() {
            vec2 o = uTexel * uDir;
            vec4 c = texture(uTex, vUv) * 0.2270270270;
            c += texture(uTex, vUv + o * 1.3846153846) * 0.3162162162;
            c += texture(uTex, vUv - o * 1.3846153846) * 0.3162162162;
            c += texture(uTex, vUv + o * 3.2307692308) * 0.0702702703;
            c += texture(uTex, vUv - o * 3.2307692308) * 0.0702702703;
            fragColor = c;
        }`;

    const shadowVertSrc = `#version 300 es
        layout(location = 0) in vec2 aPos;
        void main() { gl_Position = vec4(aPos, 0.0, 1.0); }`;
    const shadowFragSrc = `#version 300 es
        precision highp float;
        out vec4 fragColor;
        void main() { fragColor = vec4(0.0); }`;

    // GradientCircleMask (mirror of Resources/Textures/Shaders/gradient_circle_mask.swsl): the
    // DamageOverlay's red/oxygen/crit vignette. Per-pixel radial alpha from the screen centre;
    // inner circle fully transparent, outer circle at darknessAlphaOuter, linear ramp between.
    const cmaskVertSrc = `#version 300 es
        layout(location = 0) in vec2 aPos;
        void main() { gl_Position = vec4(aPos, 0.0, 1.0); }`;
    const cmaskFragSrc = `#version 300 es
        precision highp float;
        uniform vec3 uColor;
        uniform float uTime;
        uniform float uInner;
        uniform float uInnerMax;
        uniform float uOuter;
        uniform float uOuterMax;
        uniform float uAlphaOuter;
        uniform vec2 uScreenSize;
        out vec4 fragColor;
        void main() {
            vec2 center = uScreenSize * 0.5;
            float dist = length(gl_FragCoord.xy - center);
            float innerRadius = mix(uInner, uInnerMax, uTime);
            float outerRadius = mix(uOuter, uOuterMax, uTime);
            float alpha;
            if (dist > outerRadius) {
                alpha = uAlphaOuter;
            } else if (dist < innerRadius) {
                alpha = 0.0;
            } else {
                float ratio = (dist - innerRadius) / max(outerRadius - innerRadius, 0.0001);
                alpha = uAlphaOuter * ratio;
            }
            fragColor = vec4(uColor, alpha);
        }`;

    function compileShader(type, src) {
        const sh = gl.createShader(type);
        gl.shaderSource(sh, src);
        gl.compileShader(sh);
        if (!gl.getShaderParameter(sh, gl.COMPILE_STATUS)) {
            throw new Error("Shader compile error: " + gl.getShaderInfoLog(sh));
        }
        return sh;
    }

    function buildProgram(vs, fs) {
        const p = gl.createProgram();
        gl.attachShader(p, vs);
        gl.attachShader(p, fs);
        gl.linkProgram(p);
        if (!gl.getProgramParameter(p, gl.LINK_STATUS)) {
            throw new Error("Program link error: " + gl.getProgramInfoLog(p));
        }
        return p;
    }

    function getUniform(p, name) {
        const l = gl.getUniformLocation(p, name);
        if (l === null) {
            throw new Error("Missing uniform " + name);
        }
        return l;
    }

    function init(canvasId) {
        canvas = document.getElementById(canvasId);
        if (!canvas) {
            throw new Error("Canvas #" + canvasId + " not found");
        }

        gl = canvas.getContext("webgl2", { alpha: false, antialias: true, depth: true, stencil: true });
        if (!gl) {
            throw new Error("WebGL2 not available");
        }

        // Render at the real window/canvas resolution rather than a fixed 1280x720 surface that is
        // CSS-stretched (the latter squashes the UI in non-16:9 windows).
        resizeCanvas(false);

        solidProgram = buildProgram(
            compileShader(gl.VERTEX_SHADER, solidVertSrc),
            compileShader(gl.FRAGMENT_SHADER, solidFragSrc));
        texProgram = buildProgram(
            compileShader(gl.VERTEX_SHADER, texVertSrc),
            compileShader(gl.FRAGMENT_SHADER, texFragSrc));
        lightProgram = buildProgram(
            compileShader(gl.VERTEX_SHADER, lightGradVertSrc),
            compileShader(gl.FRAGMENT_SHADER, lightGradFragSrc));
        shadowProgram = buildProgram(
            compileShader(gl.VERTEX_SHADER, shadowVertSrc),
            compileShader(gl.FRAGMENT_SHADER, shadowFragSrc));
        blurProgram = buildProgram(
            compileShader(gl.VERTEX_SHADER, blurVertSrc),
            compileShader(gl.FRAGMENT_SHADER, blurFragSrc));
        cmaskProgram = buildProgram(
            compileShader(gl.VERTEX_SHADER, cmaskVertSrc),
            compileShader(gl.FRAGMENT_SHADER, cmaskFragSrc));

        // Cache uniform locations.
        uLightColorLoc = getUniform(lightProgram, "uColor");
        uLightFalloffLoc = getUniform(lightProgram, "uFalloff");
        uLightRangeLoc = getUniform(lightProgram, "uRange");
        uLightCurveLoc = getUniform(lightProgram, "uCurve");
        uMaskTexLoc = getUniform(lightProgram, "uMaskTex");
        uMaskOnLoc = getUniform(lightProgram, "uMaskOn");
        uMaskRotLoc = getUniform(lightProgram, "uMaskRot");
        uTexLoc = getUniform(texProgram, "uTex");
        uLightOnLoc = getUniform(texProgram, "uLightOn");
        uLightTexLoc = getUniform(texProgram, "uLightTex");
        uScreenSizeLoc = getUniform(texProgram, "uScreenSize");
        uBlurTexLoc = getUniform(blurProgram, "uTex");
        uBlurTexelLoc = getUniform(blurProgram, "uTexel");
        uBlurDirLoc = getUniform(blurProgram, "uDir");
        uCmaskColorLoc = getUniform(cmaskProgram, "uColor");
        uCmaskTimeLoc = getUniform(cmaskProgram, "uTime");
        uCmaskInnerLoc = getUniform(cmaskProgram, "uInner");
        uCmaskInnerMaxLoc = getUniform(cmaskProgram, "uInnerMax");
        uCmaskOuterLoc = getUniform(cmaskProgram, "uOuter");
        uCmaskOuterMaxLoc = getUniform(cmaskProgram, "uOuterMax");
        uCmaskAlphaOuterLoc = getUniform(cmaskProgram, "uAlphaOuter");
        uCmaskScreenSizeLoc = getUniform(cmaskProgram, "uScreenSize");

        // persistent VBOs for batching (one per format; contents replaced per flush)
        gl.bindBuffer(gl.ARRAY_BUFFER, gl.createBuffer());

        gl.useProgram(texProgram);
        gl.uniform2f(uScreenSizeLoc, canvas.width, canvas.height);

        gl.useProgram(solidProgram);
        gl.clearColor(0.0, 0.0, 0.0, 1.0);
        gl.enable(gl.BLEND);
        gl.blendFunc(gl.SRC_ALPHA, gl.ONE_MINUS_SRC_ALPHA);
        gl.disable(gl.DEPTH_TEST);
        gl.viewport(0, 0, canvas.width, canvas.height);

        initInput();
        window.addEventListener("resize", function () { resizeCanvas(true); });

        flushPendingTexOps();

        return true;
    }

    // Resizes the WebGL backing store to the window's logical size and keeps the engine (and the
    // light FBO) in sync. notifyNet=false is used during init before the canvas is fully ready.
    function resizeCanvas(notifyNet) {
        if (!canvas) return;
        const w = Math.max(1, Math.floor(window.innerWidth || 1280));
        const h = Math.max(1, Math.floor(window.innerHeight || 720));
        if (canvas.width === w && canvas.height === h)
            return;

        canvas.width = w;
        canvas.height = h;
        if (gl) {
            gl.viewport(0, 0, w, h);
            if (texProgram !== null && uScreenSizeLoc !== null) {
                gl.useProgram(texProgram);
                gl.uniform2f(uScreenSizeLoc, w, h);
            }
            // Light/blur FBOs are screen-sized: rebuild them at the new resolution.
            disposeLightResources();
            // The UI-compositing cache is screen-sized and pixel-stale after a resize; drop it so
            // the next chrome re-bake recreates it (and the engine forces that re-bake).
            disposeUiCache();
        }

        if (notifyNet && window.DotNet) {
            try { DotNet.invokeMethodAsync("SSMV.WebClient", "OnResize", w, h); }
            catch (e) { console.error("SSMVWebGL: resize notify failed", e); }
        }
    }

    function disposeLightResources() {
        if (!gl) return;
        try {
            if (lightFbo) gl.deleteFramebuffer(lightFbo);
            if (lightBlurFbo) gl.deleteFramebuffer(lightBlurFbo);
            if (lightTex) gl.deleteTexture(lightTex);
            if (lightBlurTex) gl.deleteTexture(lightBlurTex);
            if (lightStencil) gl.deleteRenderbuffer(lightStencil);
        } catch (e) { /* ignore */ }
        lightFbo = lightBlurFbo = null;
        lightTex = lightBlurTex = lightStencil = null;
        lightReady = false;
    }

    // ---- batched drawing ----
    // Attributes use layed-out strides; VAOs are configured once and reused for every flush.

    function flushBatch() {
        if (batchKind === "solid" && solidVertsCount > 0) {
            drawSolidBatch();
        } else if (batchKind === "tex" && texVertsCount > 0) {
            drawTexBatch();
        }
        batchKind = null;
        batchTexId = 0;
    }

    function drawSolidBatch() {
        const n = solidVertsCount; // 6 verts per quad
        if (n === 0) return;
        gl.useProgram(solidProgram);
        const vao = getSolidVao();
        gl.bindVertexArray(vao);
        const vbo = getSolidVbo();
        gl.bindBuffer(gl.ARRAY_BUFFER, vbo);
        gl.bufferData(gl.ARRAY_BUFFER, solidVerts.subarray(0, n * 6), gl.DYNAMIC_DRAW);
        gl.drawArrays(gl.TRIANGLES, 0, n);
        statDrawCalls++;
        solidVertsCount = 0;
    }

    function drawTexBatch() {
        const n = texVertsCount; // 6 verts per quad
        if (n === 0) return;
        const t = textures[batchTexId];
        if (!t) { texVertsCount = 0; return; }
        gl.useProgram(texProgram);
        gl.uniform2f(uScreenSizeLoc, canvas.width, canvas.height);
        // texture unit 0: the sprite
        gl.activeTexture(gl.TEXTURE0);
        gl.bindTexture(gl.TEXTURE_2D, t.tex);
        gl.uniform1i(uTexLoc, 0);
        // While baking the UI-compositing cache the chrome must be UNSHADED (never multiplied by a
        // world lightmap); uiCacheActive forces uLightOn=0 for the whole re-bake.
        if ((litActive && lightReady) && !uiCacheActive) {
            gl.activeTexture(gl.TEXTURE1);
            gl.bindTexture(gl.TEXTURE_2D, lightTex);
            gl.uniform1i(uLightOnLoc, 1);
            gl.uniform1i(uLightTexLoc, 1);
            gl.activeTexture(gl.TEXTURE0);
        } else {
            gl.uniform1i(uLightOnLoc, 0);
        }
        const vao = getTexVao();
        gl.bindVertexArray(vao);
        const vbo = getTexVbo();
        gl.bindBuffer(gl.ARRAY_BUFFER, vbo);
        gl.bufferData(gl.ARRAY_BUFFER, texVerts.subarray(0, n * 8), gl.DYNAMIC_DRAW);
        gl.drawArrays(gl.TRIANGLES, 0, n);
        statDrawCalls++;
        texVertsCount = 0;
    }

    // Lazily created, so old contexts / tests don't pay if never used.
    let lazySolidVao = null, lazySolidVbo = null, lazyTexVao = null, lazyTexVbo = null, lazyLightVao = null, lazyLightVbo = null, lazyShadowVao = null, lazyShadowVbo = null, lazyBlurVao = null, lazyBlurVbo = null;
    let lazyCmaskVao = null, lazyCmaskVbo = null;
    // Persistent tile-layer instance geometry (uploaded rarely, re-drawn per frame).
    let tileVbo = null, tileVao = null, tileVertCount = 0, tileAtlasTex = 0;
    function getSolidVao() {
        if (!lazySolidVao) {
            lazySolidVao = gl.createVertexArray();
            gl.bindVertexArray(lazySolidVao);
            const vbo = getSolidVbo();
            gl.bindBuffer(gl.ARRAY_BUFFER, vbo);
            gl.enableVertexAttribArray(0);
            gl.vertexAttribPointer(0, 2, gl.FLOAT, false, 24, 0);
            gl.enableVertexAttribArray(1);
            gl.vertexAttribPointer(1, 4, gl.FLOAT, false, 24, 8);
        }
        return lazySolidVao;
    }
    function getSolidVbo() {
        if (!lazySolidVbo) lazySolidVbo = gl.createBuffer();
        return lazySolidVbo;
    }
    function getTexVao() {
        if (!lazyTexVao) {
            lazyTexVao = gl.createVertexArray();
            gl.bindVertexArray(lazyTexVao);
            const vbo = getTexVbo();
            gl.bindBuffer(gl.ARRAY_BUFFER, vbo);
            gl.enableVertexAttribArray(0);
            gl.vertexAttribPointer(0, 2, gl.FLOAT, false, 32, 0);
            gl.enableVertexAttribArray(1);
            gl.vertexAttribPointer(1, 2, gl.FLOAT, false, 32, 8);
            gl.enableVertexAttribArray(2);
            gl.vertexAttribPointer(2, 4, gl.FLOAT, false, 32, 16);
        }
        return lazyTexVao;
    }
    function getTexVbo() {
        if (!lazyTexVbo) lazyTexVbo = gl.createBuffer();
        return lazyTexVbo;
    }

    // Append a solid quad (4 NDC corners) as 2 triangles.
    // IMPORTANT: the engine feeds corners in a "Z" order (TL,TR,BL,BR / SW,SE,NW,NE), i.e. p0-p1 and
    // p2-p3 are the two parallel edges. The old code drew these as a TRIANGLE_STRIP whose two
    // triangles were (v0,v1,v2) and (v1,v3,v2) — a shared v1<->v2 diagonal. We must reproduce exactly
    // that pair; using (v0,v1,v2)+(v0,v2,v3) instead shares a DIFFERENT edge and leaves one triangle
    // of every quad unrendered (the "triangle missing" bug).
    function addSolid(a, b, c, d, r, g, bl, al) {
        const need = (solidVertsCount + 6) * 6;
        if (need > solidVerts.length) {
            const grown = new Float32Array(Math.max(need, solidVerts.length * 2));
            grown.set(solidVerts);
            solidVerts = grown;
        }
        const v = solidVerts;
        let o = solidVertsCount * 6;
        const flush6 = (p) => { v[o] = p[0]; v[o + 1] = p[1]; v[o + 2] = r; v[o + 3] = g; v[o + 4] = bl; v[o + 5] = al; o += 6; };
        flush6(a); flush6(b); flush6(c);
        flush6(b); flush6(d); flush6(c);
        solidVertsCount += 6;
    }

    // Append a textured quad (4 NDC corners + per-corner uv) as 2 triangles (see addSolid note).
    function addTex(a, b, c, d, ua, va, ub, vb, uc, vc, ud, vd, r, g, bl, al) {
        const need = (texVertsCount + 6) * 8;
        if (need > texVerts.length) {
            const grown = new Float32Array(Math.max(need, texVerts.length * 2));
            grown.set(texVerts);
            texVerts = grown;
        }
        const v = texVerts;
        let o = texVertsCount * 8;
        const push = (p, u, vt) => { v[o] = p[0]; v[o + 1] = p[1]; v[o + 2] = u; v[o + 3] = vt; v[o + 4] = r; v[o + 5] = g; v[o + 6] = bl; v[o + 7] = al; o += 8; };
        push(a, ua, va); push(b, ub, vb); push(c, uc, vc);
        push(b, ub, vb); push(d, ud, vd); push(c, uc, vc);
        texVertsCount += 6;
    }

    // Bulk-append nQuads interleaved quads straight from the binary DataView into the tex vertex
    // buffer. Payload per quad at `q0` (matching addTex's triangulation): 8 pos + 8 uv + 4 color,
    // corners (a,b,c,d) -> triangles (a,b,c)(b,d,c). No per-quad intermediate arrays — the world
    // pass already sent these quads as one batched run.
    function appendTexRunBulk(dv, q0, nQuads) {
        const need = (texVertsCount + nQuads * 6) * 8;
        if (need > texVerts.length) {
            const grown = new Float32Array(Math.max(need, texVerts.length * 2));
            grown.set(texVerts);
            texVerts = grown;
        }
        const v = texVerts;
        let o = texVertsCount * 8;
        let q = q0;
        for (let k = 0; k < nQuads; k++) {
            const a0 = dv.getFloat32(q, true), a1 = dv.getFloat32(q + 4, true);
            const b0 = dv.getFloat32(q + 8, true), b1 = dv.getFloat32(q + 12, true);
            const c0 = dv.getFloat32(q + 16, true), c1 = dv.getFloat32(q + 20, true);
            const d0 = dv.getFloat32(q + 24, true), d1 = dv.getFloat32(q + 28, true);
            const ua = dv.getFloat32(q + 32, true), va = dv.getFloat32(q + 36, true);
            const ub = dv.getFloat32(q + 40, true), vb = dv.getFloat32(q + 44, true);
            const uc = dv.getFloat32(q + 48, true), vc = dv.getFloat32(q + 52, true);
            const ud = dv.getFloat32(q + 56, true), vd = dv.getFloat32(q + 60, true);
            const r = dv.getFloat32(q + 64, true), g = dv.getFloat32(q + 68, true), bl = dv.getFloat32(q + 72, true), al = dv.getFloat32(q + 76, true);
            q += 80;
            v[o] = a0; v[o + 1] = a1; v[o + 2] = ua; v[o + 3] = va; v[o + 4] = r; v[o + 5] = g; v[o + 6] = bl; v[o + 7] = al; o += 8;
            v[o] = b0; v[o + 1] = b1; v[o + 2] = ub; v[o + 3] = vb; v[o + 4] = r; v[o + 5] = g; v[o + 6] = bl; v[o + 7] = al; o += 8;
            v[o] = c0; v[o + 1] = c1; v[o + 2] = uc; v[o + 3] = vc; v[o + 4] = r; v[o + 5] = g; v[o + 6] = bl; v[o + 7] = al; o += 8;
            v[o] = b0; v[o + 1] = b1; v[o + 2] = ub; v[o + 3] = vb; v[o + 4] = r; v[o + 5] = g; v[o + 6] = bl; v[o + 7] = al; o += 8;
            v[o] = d0; v[o + 1] = d1; v[o + 2] = ud; v[o + 3] = vd; v[o + 4] = r; v[o + 5] = g; v[o + 6] = bl; v[o + 7] = al; o += 8;
            v[o] = c0; v[o + 1] = c1; v[o + 2] = uc; v[o + 3] = vc; v[o + 4] = r; v[o + 5] = g; v[o + 6] = bl; v[o + 7] = al; o += 8;
        }
        texVertsCount += nQuads * 6;
        statBatched += nQuads;
    }

    // ---- light FBO (per-pixel lighting) ----

    let lightingBrokenNotified = false;

    function notifyLightingBroken() {
        if (lightingBrokenNotified) return;
        lightingBrokenNotified = true;
        try { if (window.DotNet) DotNet.invokeMethodAsync("SSMV.WebClient", "OnLightingBroken"); }
        catch (e) { console.error("SSMVWebGL: notify lighting broken failed", e); }
    }

    function notifyLightingRestored() {
        if (!lightingBrokenNotified) return;
        lightingBrokenNotified = false;
        try { if (window.DotNet) DotNet.invokeMethodAsync("SSMV.WebClient", "OnLightingRestored"); }
        catch (e) { console.error("SSMVWebGL: notify lighting restored failed", e); }
    }

    function ensureLightResources() {
        // A previously-created-but-incomplete FBO set must not latch the renderer unlit forever
        // (that renders the whole world full-bright/white). Dispose and retry.
        if (lightTex && !lightReady)
            disposeLightResources();
        if (lightTex)
            return lightReady;
        try {
            lightTex = gl.createTexture();
            gl.activeTexture(gl.TEXTURE1);
            gl.bindTexture(gl.TEXTURE_2D, lightTex);
            gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, canvas.width, canvas.height, 0, gl.RGBA, gl.UNSIGNED_BYTE, null);
            gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR);
            gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.LINEAR);
            gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
            gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
            lightFbo = gl.createFramebuffer();
            gl.bindFramebuffer(gl.FRAMEBUFFER, lightFbo);
            gl.framebufferTexture2D(gl.FRAMEBUFFER, gl.COLOR_ATTACHMENT0, gl.TEXTURE_2D, lightTex, 0);
            // Depth-stencil renderbuffer: the stencil is used for per-light shadow volumes.
            lightStencil = gl.createRenderbuffer();
            gl.bindRenderbuffer(gl.RENDERBUFFER, lightStencil);
            gl.renderbufferStorage(gl.RENDERBUFFER, gl.DEPTH24_STENCIL8, canvas.width, canvas.height);
            gl.framebufferRenderbuffer(gl.FRAMEBUFFER, gl.DEPTH_STENCIL_ATTACHMENT, gl.RENDERBUFFER, lightStencil);
            const st = gl.checkFramebufferStatus(gl.FRAMEBUFFER);

            // Second colour target for the separable blur (no stencil needed).
            lightBlurTex = gl.createTexture();
            gl.bindTexture(gl.TEXTURE_2D, lightBlurTex);
            gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, canvas.width, canvas.height, 0, gl.RGBA, gl.UNSIGNED_BYTE, null);
            gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR);
            gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.LINEAR);
            gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
            gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
            lightBlurFbo = gl.createFramebuffer();
            gl.bindFramebuffer(gl.FRAMEBUFFER, lightBlurFbo);
            gl.framebufferTexture2D(gl.FRAMEBUFFER, gl.COLOR_ATTACHMENT0, gl.TEXTURE_2D, lightBlurTex, 0);
            const st2 = gl.checkFramebufferStatus(gl.FRAMEBUFFER);

            gl.bindFramebuffer(gl.FRAMEBUFFER, null);
            gl.bindRenderbuffer(gl.RENDERBUFFER, null);
            gl.activeTexture(gl.TEXTURE0);
            if (st !== gl.FRAMEBUFFER_COMPLETE) throw new Error("light FBO incomplete (" + st + ")");
            if (st2 !== gl.FRAMEBUFFER_COMPLETE) throw new Error("light blur FBO incomplete (" + st2 + ")");
            lightReady = true;
            notifyLightingRestored();
        } catch (e) {
            console.error("SSMVWebGL: light FBO setup failed: " + e);
            lightReady = false;
        }
        return lightReady;
    }

    function lightingSupported() {
        if (!gl) return false;
        try { return ensureLightResources(); } catch (e) { return false; }
    }

    // ---- UI compositing cache (opt-in) ----
    // The static HUD chrome is rendered once into an offscreen texture and re-blitted each frame
    // instead of re-drawing every control (which is the ~30 ms "ui" CPU cost when the client must
    // redraw the whole immediate-mode control tree). The WORLD is rendered live separately and the
    // cached chrome is blitted OVER it; the cache holds pre-multiplied pixels so the blit uses
    // (ONE, ONE_MINUS_SRC_ALPHA). See ClydeWebGL.TryRenderUI / ?uicache=1. The cache is screen-sized
    // and is disposed on resize (the chrome is then re-baked at the new size by the next refresh).
    let uiCacheFbo = null, uiCacheTex = null, uiCacheReady = false;
    let uiCacheVao = null, uiCacheVbo = null;
    // True while a chrome re-bake is in progress: forces UNSHADED drawing so the baked chrome is
    // never multiplied by a stale world lightmap, no matter what litActive says.
    let uiCacheActive = false;

    function ensureUiCache() {
        if (!gl) return false;
        if (uiCacheFbo) return uiCacheReady;
        try {
            uiCacheTex = gl.createTexture();
            gl.activeTexture(gl.TEXTURE0);
            gl.bindTexture(gl.TEXTURE_2D, uiCacheTex);
            gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, canvas.width, canvas.height, 0, gl.RGBA, gl.UNSIGNED_BYTE, null);
            gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR);
            gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.LINEAR);
            gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
            gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
            uiCacheFbo = gl.createFramebuffer();
            gl.bindFramebuffer(gl.FRAMEBUFFER, uiCacheFbo);
            gl.framebufferTexture2D(gl.FRAMEBUFFER, gl.COLOR_ATTACHMENT0, gl.TEXTURE_2D, uiCacheTex, 0);
            const st = gl.checkFramebufferStatus(gl.FRAMEBUFFER);
            gl.bindFramebuffer(gl.FRAMEBUFFER, null);
            gl.activeTexture(gl.TEXTURE0);
            if (st !== gl.FRAMEBUFFER_COMPLETE) throw new Error("ui cache FBO incomplete (" + st + ")");
            uiCacheReady = true;

            // Full-screen blit VAO. The texProgram reads aColor (location 2, 4 floats) as a
            // multiplier — omitting it multiplied the baked chrome by garbage (dark, colourless).
            // Stride must match getTexVao: pos(8) + uv(8) + color(16) = 32.
            uiCacheVao = gl.createVertexArray();
            gl.bindVertexArray(uiCacheVao);
            uiCacheVbo = gl.createBuffer();
            gl.bindBuffer(gl.ARRAY_BUFFER, uiCacheVbo);
            gl.enableVertexAttribArray(0);
            gl.vertexAttribPointer(0, 2, gl.FLOAT, false, 32, 0);
            gl.enableVertexAttribArray(1);
            gl.vertexAttribPointer(1, 2, gl.FLOAT, false, 32, 8);
            gl.enableVertexAttribArray(2);
            gl.vertexAttribPointer(2, 4, gl.FLOAT, false, 32, 16);
            gl.bindVertexArray(null);
        } catch (e) {
            console.error("SSMVWebGL: ui cache FBO setup failed: " + e);
            uiCacheReady = false;
        }
        return uiCacheReady;
    }

    function disposeUiCache() {
        if (!gl) return;
        try {
            if (uiCacheFbo) gl.deleteFramebuffer(uiCacheFbo);
            if (uiCacheTex) gl.deleteTexture(uiCacheTex);
            if (uiCacheVao) gl.deleteVertexArray(uiCacheVao);
            if (uiCacheVbo) gl.deleteBuffer(uiCacheVbo);
        } catch (e) { /* ignore */ }
        uiCacheFbo = null;
        uiCacheTex = null;
        uiCacheReady = false;
        uiCacheVao = null;
        uiCacheVbo = null;
    }

    // Begins a chrome re-bake: bind the cache FBO, clear it transparent, arm unlit drawing.
    // The build MUST NOT inherit stale GL clip state — any leftover scissor from the world/overlay
    // pass would clip the clear and the chrome draws (that produced dark uninitialized cache areas
    // and UI missing from half the screen on some GPUs). Scissor and stencil are forced off; the UI
    // controls re-enable scissor themselves via the scissor commands as they draw.
    function uiCacheBegin() {
        if (!ensureUiCache()) return;
        flushBatch();
        uiCacheActive = true;
        gl.bindFramebuffer(gl.FRAMEBUFFER, uiCacheFbo);
        gl.viewport(0, 0, canvas.width, canvas.height);
        gl.disable(gl.SCISSOR_TEST);
        gl.disable(gl.STENCIL_TEST);
        gl.stencilMask(0xFF);
        gl.disable(gl.BLEND);
        gl.colorMask(true, true, true, true);
        gl.clearColor(0, 0, 0, 0);
        gl.clear(gl.COLOR_BUFFER_BIT);
        gl.enable(gl.BLEND);
        gl.blendFunc(gl.SRC_ALPHA, gl.ONE_MINUS_SRC_ALPHA);
    }

    // Ends a chrome re-bake: draw any queued chrome geometry INTO the cache FBO, then bind the main
    // framebuffer and blit the (pre-multiplied) cache over it.
    function uiCacheEnd() {
        flushBatch(); // must stay bound to the cache FBO: the chrome commands drawn so far land here
        uiCacheActive = false;
        gl.bindFramebuffer(gl.FRAMEBUFFER, null);
        gl.viewport(0, 0, canvas.width, canvas.height);
        uiCacheBlit();
    }

    // Blits the cached chrome over the current framebuffer (pre-multiplied source blending).
    function uiCacheBlit() {
        if (!uiCacheTex || !uiCacheReady) return;
        flushBatch();
        // A chrome re-bake may have left a scissor active; the blit must cover the whole screen.
        const scissorWasOn = gl.isEnabled(gl.SCISSOR_TEST);
        const stencilWasOn = gl.isEnabled(gl.STENCIL_TEST);
        if (scissorWasOn) gl.disable(gl.SCISSOR_TEST);
        if (stencilWasOn) gl.disable(gl.STENCIL_TEST);
        gl.useProgram(texProgram);
        gl.uniform2f(uScreenSizeLoc, canvas.width, canvas.height);
        gl.activeTexture(gl.TEXTURE0);
        gl.bindTexture(gl.TEXTURE_2D, uiCacheTex);
        gl.uniform1i(uTexLoc, 0);
        gl.uniform1i(uLightOnLoc, 0);
        gl.bindVertexArray(uiCacheVao);
        gl.bindBuffer(gl.ARRAY_BUFFER, uiCacheVbo);
        gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([
            // pos(+uv+white color) — screen bottom samples texture bottom (v=0); top samples v=1.
            -1, -1, 0, 0, 1, 1, 1, 1,  1, -1, 1, 0, 1, 1, 1, 1,  -1, 1, 0, 1, 1, 1, 1, 1,
            -1, 1, 0, 1, 1, 1, 1, 1,   1, -1, 1, 0, 1, 1, 1, 1,   1, 1, 1, 1, 1, 1, 1, 1,
        ]), gl.DYNAMIC_DRAW);
        // Pre-multiplied source: the cache was composited onto a transparent FBO, so its RGB is
        // already multiplied by alpha and must be added, not re-blended by SRC_ALPHA.
        const blendWasOn = gl.isEnabled(gl.BLEND);
        if (!blendWasOn) gl.enable(gl.BLEND);
        gl.blendFunc(gl.ONE, gl.ONE_MINUS_SRC_ALPHA);
        gl.drawArrays(gl.TRIANGLES, 0, 6);
        gl.blendFunc(gl.SRC_ALPHA, gl.ONE_MINUS_SRC_ALPHA);
        if (!blendWasOn) gl.disable(gl.BLEND);
        if (scissorWasOn) gl.enable(gl.SCISSOR_TEST);
        if (stencilWasOn) gl.enable(gl.STENCIL_TEST);
        statDrawCalls++;
    }


    function getBlurVao() {
        if (!lazyBlurVao) {
            lazyBlurVao = gl.createVertexArray();
            gl.bindVertexArray(lazyBlurVao);
            gl.bindBuffer(gl.ARRAY_BUFFER, getBlurVbo());
            gl.enableVertexAttribArray(0);
            gl.vertexAttribPointer(0, 2, gl.FLOAT, false, 16, 0);
            gl.enableVertexAttribArray(1);
            gl.vertexAttribPointer(1, 2, gl.FLOAT, false, 16, 8);
        }
        return lazyBlurVao;
    }
    function getBlurVbo() {
        if (!lazyBlurVbo) lazyBlurVbo = gl.createBuffer();
        return lazyBlurVbo;
    }

    // 5-tap separable Gaussian blur of the lightmap (A -> B horizontally, B -> A vertically).
    // This softens the binary stencil shadow edges to match the desktop's soft-shadow look.
    function blurLightMap() {
        if (!lightReady || !lightTex || !lightBlurTex) return;
        const scissorWasOn = gl.isEnabled(gl.SCISSOR_TEST);
        const blendWasOn = gl.isEnabled(gl.BLEND);
        if (scissorWasOn) gl.disable(gl.SCISSOR_TEST);
        gl.disable(gl.BLEND);
        gl.disable(gl.STENCIL_TEST);
        gl.colorMask(true, true, true, true);

        gl.useProgram(blurProgram);
        gl.bindVertexArray(getBlurVao());
        gl.bindBuffer(gl.ARRAY_BUFFER, getBlurVbo());
        gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([
            -1, -1, 0, 0,  1, -1, 1, 0,  -1, 1, 0, 1,
            -1, 1, 0, 1,   1, -1, 1, 0,   1, 1, 1, 1,
        ]), gl.DYNAMIC_DRAW);
        gl.activeTexture(gl.TEXTURE0);
        gl.uniform1i(uBlurTexLoc, 0);
        gl.uniform2f(uBlurTexelLoc, 1 / canvas.width, 1 / canvas.height);

        // Horizontal: lightTex -> lightBlurTex.
        gl.bindFramebuffer(gl.FRAMEBUFFER, lightBlurFbo);
        gl.viewport(0, 0, canvas.width, canvas.height);
        gl.bindTexture(gl.TEXTURE_2D, lightTex);
        gl.uniform2f(uBlurDirLoc, 1, 0);
        gl.drawArrays(gl.TRIANGLES, 0, 6);

        // Vertical: lightBlurTex -> lightTex.
        gl.bindFramebuffer(gl.FRAMEBUFFER, lightFbo);
        gl.viewport(0, 0, canvas.width, canvas.height);
        gl.bindTexture(gl.TEXTURE_2D, lightBlurTex);
        gl.uniform2f(uBlurDirLoc, 0, 1);
        gl.drawArrays(gl.TRIANGLES, 0, 6);

        gl.bindFramebuffer(gl.FRAMEBUFFER, null);
        gl.viewport(0, 0, canvas.width, canvas.height);
        if (blendWasOn) gl.enable(gl.BLEND);
        gl.blendFunc(gl.SRC_ALPHA, gl.ONE_MINUS_SRC_ALPHA);
        if (scissorWasOn) gl.enable(gl.SCISSOR_TEST);
    }

    // Renders the accumulated ambient + lights into the light FBO, then arms the lit span.
    // Each shadow-casting light is masked by 2D stencil shadow volumes: for the light, the silhouette
    // edges of every nearby occluder polygon are extruded away from the light into the stencil buffer,
    // then the light's radial gradient is added only where the stencil is clear (unoccluded).
    // Robustness: the whole pass is guarded — if any light/occluder fails mid-loop, we must not
    // leave the world drawing with `litActive` false (the C# still emits FBO-white-tinted tiles for
    // that frame, which render as a big WHITE floor when no lightmap is applied). On failure we
    // notify the engine so it drops to the per-object-tint fallback on the next frame, and we log.
    function runLightPass() {
        flushBatch();
        if (!ensureLightResources()) {
            notifyLightingBroken();
            pendingLights = [];
            pendingAmbient = [1, 1, 1];
            return; // stay unlit (fully bright) rather than sample a broken texture
        }
        _lp0 = performance.now();
        let amb = pendingAmbient;
        let scissorWasOn = false;
        try {
        // The FBO is full-screen: temporarily disable any active scissor so the clear and the
        // additive light quads aren't clipped to a screen sub-rect, then restore it.
        scissorWasOn = gl.isEnabled(gl.SCISSOR_TEST);
        if (scissorWasOn) gl.disable(gl.SCISSOR_TEST);

        gl.bindFramebuffer(gl.FRAMEBUFFER, lightFbo);
        gl.viewport(0, 0, canvas.width, canvas.height);

        // Ambient clear (color + stencil).
        gl.disable(gl.BLEND);
        gl.colorMask(true, true, true, true);
        gl.clearColor(amb[0], amb[1], amb[2], 1);
        gl.stencilMask(0xFF);
        gl.clearStencil(0);
        gl.clear(gl.COLOR_BUFFER_BIT | gl.STENCIL_BUFFER_BIT);
        gl.enable(gl.STENCIL_TEST);

        // Programs/VAOs we'll reuse.
        const lightVao = getLightVao();
        const lightVbo = getLightVbo();
        const shadowVao = getShadowVao();
        const shadowVbo = getShadowVbo();

        gl.useProgram(lightProgram);
        gl.bindVertexArray(lightVao);
        gl.bindBuffer(gl.ARRAY_BUFFER, lightVbo);

        for (const L of pendingLights) {
            // One bad light (NaN geometry, missing mask, GL hiccup) must never abort the whole
            // light pass: that would leave litActive=false for the frame while the engine still
            // emitted FBO-white-tinted tiles => the whole floor renders WHITE. Skip the bad light
            // instead (the next light resets the stencil/shadow state it may have dirtied).
            try {
            const r = Math.max(0, L.rad);
            const hw = r / Math.max(1, canvas.width / 2);
            const hh = r / Math.max(1, canvas.height / 2);
            const cx = L.nx, cy = L.ny;

            const sh0 = performance.now();
            const shadowVerts = L.castShadows ? buildShadowVerts(L, hw, hh) : EMPTY_F32;
            const shd = performance.now() - sh0;
            prof.shadowMs += shd;
            if (profAcc) profAcc.shadowMs += shd;

            // 1) Build the shadow volume into the stencil buffer (colour writes off).
            if (shadowVerts.length > 0) {
                gl.clearStencil(0);
                gl.stencilMask(0xFF);
                gl.clear(gl.STENCIL_BUFFER_BIT); // stencil-only clear; ambient colour preserved
                gl.colorMask(false, false, false, false);
                gl.disable(gl.BLEND);
                gl.useProgram(shadowProgram);
                gl.bindVertexArray(shadowVao);
                gl.bindBuffer(gl.ARRAY_BUFFER, shadowVbo);
                gl.bufferData(gl.ARRAY_BUFFER, shadowVerts, gl.DYNAMIC_DRAW);
                gl.stencilFunc(gl.ALWAYS, 1, 0xFF);
                gl.stencilOp(gl.KEEP, gl.KEEP, gl.REPLACE);
                gl.drawArrays(gl.TRIANGLES, 0, shadowVerts.length / 2);
            } else {
                gl.clearStencil(0);
                gl.stencilMask(0xFF);
                gl.clear(gl.STENCIL_BUFFER_BIT);
            }

            // 2) Add the light where the stencil is clear (i.e. not in shadow).
            gl.colorMask(true, true, true, true);
            gl.enable(gl.BLEND);
            gl.blendFunc(gl.ONE, gl.ONE); // additive
            gl.useProgram(lightProgram);
            gl.bindVertexArray(lightVao);
            gl.bindBuffer(gl.ARRAY_BUFFER, lightVbo);
            const verts = new Float32Array([
                cx - hw, cy - hh, -1, -1,
                cx + hw, cy - hh, 1, -1,
                cx - hw, cy + hh, -1, 1,
                cx - hw, cy + hh, -1, 1,
                cx + hw, cy - hh, 1, -1,
                cx + hw, cy + hh, 1, 1,
            ]);
            gl.bufferData(gl.ARRAY_BUFFER, verts, gl.DYNAMIC_DRAW);
            gl.uniform4f(uLightColorLoc, L.r, L.g, L.b, 1);
            gl.uniform1f(uLightFalloffLoc, L.falloff);
            gl.uniform1f(uLightRangeLoc, L.range);
            gl.uniform1f(uLightCurveLoc, L.curve);
            if (L.hasMask) {
                const maskTex = textures[L.maskId];
                if (!maskTex) {
                    // A masked light (emergency cone, flashlight, etc.) must never degrade to an
                    // unmasked full circle: that floods whole rooms with its colour. Skip it.
                    gl.activeTexture(gl.TEXTURE0);
                    continue;
                }
                gl.activeTexture(gl.TEXTURE2);
                gl.bindTexture(gl.TEXTURE_2D, maskTex.tex);
                gl.uniform1i(uMaskTexLoc, 2);
                gl.uniform1i(uMaskOnLoc, 1);
                gl.uniform1f(uMaskRotLoc, -L.maskRot);
            } else {
                gl.uniform1i(uMaskOnLoc, 0);
            }
            gl.activeTexture(gl.TEXTURE0);
            gl.stencilFunc(gl.NOTEQUAL, 1, 0xFF); // draw only where stencil == 0 (lit)
            gl.stencilOp(gl.KEEP, gl.KEEP, gl.KEEP);
            gl.drawArrays(gl.TRIANGLES, 0, 6);
            } catch (e) {
                console.error("SSMVWebGL: light span failed for one light (skipped): " + e);
            }
        }

        gl.disable(gl.STENCIL_TEST);
        gl.colorMask(true, true, true, true);
        gl.bindFramebuffer(gl.FRAMEBUFFER, null);
        gl.viewport(0, 0, canvas.width, canvas.height);
        // The ambient clear disables blending, and only the point-light loop re-enables it.
        // With no visible lights (e.g. while the camera moves), transparent white sprite/overlay
        // pixels would overwrite the floor as solid white. Always restore world/UI alpha blending.
        gl.enable(gl.BLEND);
        gl.blendFunc(gl.SRC_ALPHA, gl.ONE_MINUS_SRC_ALPHA);
        if (scissorWasOn) gl.enable(gl.SCISSOR_TEST);
        // Soften the (binary) stencil shadow edges; skip when the scene is ambient-only.
        if (pendingLights.length > 0)
            blurLightMap();
        const lpD = performance.now() - _lp0;
        prof.lightMs += lpD;
        if (profAcc) profAcc.lightMs += lpD;
        lightDiag = { ready: true, lit: true, lights: pendingLights.length, ambient: amb.slice(), occluders: pendingOccluders.length };
        litActive = true;
        pendingLights = [];
        // Keep pendingOccluders: the FOV pass later in the same world span reuses them.
        pendingAmbient = [1, 1, 1];
        } catch (e) {
            // If any light/occluder/blur op threw, we must NOT leave the engine rendering its
            // FBO-white-tinted world with litActive=false (=> whole floor draws WHITE). Tell the
            // engine the light FBO is unreliable so it drops to the per-object tint next frame
            // (tiles are then shaded, never white), restore GL state, and skip this span.
            console.error("SSMVWebGL: light pass failed (skipping span): " + e);
            notifyLightingBroken();
            try {
                gl.disable(gl.STENCIL_TEST);
                gl.colorMask(true, true, true, true);
                gl.bindFramebuffer(gl.FRAMEBUFFER, null);
                gl.viewport(0, 0, canvas.width, canvas.height);
                gl.enable(gl.BLEND);
                gl.blendFunc(gl.SRC_ALPHA, gl.ONE_MINUS_SRC_ALPHA);
                if (scissorWasOn) gl.enable(gl.SCISSOR_TEST);
            } catch (e2) { /* ignore */ }
        }
    }

    const EMPTY_F32 = new Float32Array(0);

    // Builds the shadow-volume triangles (NDC, 2 floats/vertex) for one light: for each occluder
    // polygon edge whose outward face points away from the light (back-facing silhouette), extrude
    // the edge away from the light into a quad. Returns the flat vertex array.
    function buildShadowVerts(L, hw, hh) {
        const out = [];
        const K = 40; // extrusion factor (far enough to cover the whole light quad)
        const lx0 = L.nx, ly0 = L.ny;
        for (let pi = 0; pi < pendingOccluders.length; pi++) {
            const poly = pendingOccluders[pi];
            const verts = poly.v;
            const n = verts.length;
            if (n < 3) continue;
            // Cheap cull: polygon bbox vs the light's NDC box.
            let pminX = 1e9, pminY = 1e9, pmaxX = -1e9, pmaxY = -1e9;
            for (let i = 0; i < n; i++) {
                const p = verts[i];
                if (p[0] < pminX) pminX = p[0];
                if (p[0] > pmaxX) pmaxX = p[0];
                if (p[1] < pminY) pminY = p[1];
                if (p[1] > pmaxY) pmaxY = p[1];
            }
            if (pmaxX < lx0 - hw || pminX > lx0 + hw || pmaxY < ly0 - hh || pminY > ly0 + hh)
                continue;
            // Signed area -> winding. Normalize outward normal orientation accordingly.
            let area = 0;
            for (let i = 0; i < n; i++) {
                const a = verts[i], b = verts[(i + 1) % n];
                area += a[0] * b[1] - b[0] * a[1];
            }
            const ccw = area > 0;
            const mask = poly.mask | 0;
            for (let i = 0; i < n; i++) {
                // Edges shared with an adjacent occluder are internal to the union of wall tiles.
                // Extruding them casts a seam/shadow across the neighbouring wall (the desktop
                // explicitly suppresses these too — see ShouldSuppressSharedOccluderEdge).
                if (((mask >>> i) & 1) !== 0)
                    continue;
                const a = verts[i], b = verts[(i + 1) % n];
                const dx = b[0] - a[0], dy = b[1] - a[1];
                // Outward normal for CCW polygon = (dy, -dx); for CW it's (-dy, dx).
                const nx = ccw ? dy : -dy;
                const ny = ccw ? -dx : dx;
                // Back-facing (casts a shadow) when the light is on the inner side: dot(out, L - a) < 0.
                if (nx * (lx0 - a[0]) + ny * (ly0 - a[1]) >= 0)
                    continue;
                // Extrude both endpoints away from the light.
                const ax = lx0 + (a[0] - lx0) * K, ay = ly0 + (a[1] - ly0) * K;
                const bx = lx0 + (b[0] - lx0) * K, by = ly0 + (b[1] - ly0) * K;
                // Quad (a, b, bFar, aFar) as two triangles.
                out.push(a[0], a[1], b[0], b[1], bx, by);
                out.push(a[0], a[1], bx, by, ax, ay);
            }
        }
        return out.length ? new Float32Array(out) : EMPTY_F32;
    }

    function endLightPass() {
        flushBatch();
        litActive = false;
    }

    // Field-of-view limiter: darken everything that is occluded from the eye. This reuses the
    // occluder polygons sent for the light pass and builds the same 2D stencil shadow volumes, but
    // with the eye as the "light". It is applied to the default framebuffer after the world pass
    // (and before the HUD/UI commands), matching the desktop's separate FOV pass.
    function runFovPass(eyeNx, eyeNy) {
        flushBatch();
        if (!gl)
            return;

        const shadowVerts = buildShadowVerts({ nx: eyeNx, ny: eyeNy }, 2, 2);
        const stencilWasOn = gl.isEnabled(gl.STENCIL_TEST);
        const blendWasOn = gl.isEnabled(gl.BLEND);

        gl.enable(gl.STENCIL_TEST);
        gl.stencilMask(0xFF);
        gl.clearStencil(0);
        gl.clear(gl.STENCIL_BUFFER_BIT);

        if (shadowVerts.length > 0) {
            gl.colorMask(false, false, false, false);
            gl.disable(gl.BLEND);
            gl.useProgram(shadowProgram);
            gl.bindVertexArray(getShadowVao());
            gl.bindBuffer(gl.ARRAY_BUFFER, getShadowVbo());
            gl.bufferData(gl.ARRAY_BUFFER, shadowVerts, gl.DYNAMIC_DRAW);
            gl.stencilFunc(gl.ALWAYS, 1, 0xFF);
            gl.stencilOp(gl.KEEP, gl.KEEP, gl.REPLACE);
            gl.drawArrays(gl.TRIANGLES, 0, shadowVerts.length / 2);
        }

        // Draw a full-screen black quad only where the stencil marks the pixel as shadowed.
        gl.colorMask(true, true, true, true);
        gl.disable(gl.BLEND);
        gl.stencilFunc(gl.EQUAL, 1, 0xFF);
        gl.stencilOp(gl.KEEP, gl.KEEP, gl.KEEP);
        gl.useProgram(solidProgram);
        gl.bindVertexArray(getSolidVao());
        gl.bindBuffer(gl.ARRAY_BUFFER, getSolidVbo());
        const fs = new Float32Array([
            -1, -1, 0, 0, 0, 1,  1, -1, 0, 0, 0, 1,  -1, 1, 0, 0, 0, 1,
            -1, 1, 0, 0, 0, 1,   1, -1, 0, 0, 0, 1,   1, 1, 0, 0, 0, 1,
        ]);
        gl.bufferData(gl.ARRAY_BUFFER, fs, gl.DYNAMIC_DRAW);
        gl.drawArrays(gl.TRIANGLES, 0, 6);
        statDrawCalls++;

        if (!stencilWasOn)
            gl.disable(gl.STENCIL_TEST);
        gl.stencilMask(0xFF);
        gl.colorMask(true, true, true, true);
        if (blendWasOn) {
            gl.enable(gl.BLEND);
            gl.blendFunc(gl.SRC_ALPHA, gl.ONE_MINUS_SRC_ALPHA);
        }
    }

    function getLightVao() {
        if (!lazyLightVao) {
            lazyLightVao = gl.createVertexArray();
            gl.bindVertexArray(lazyLightVao);
            const vbo = getLightVbo();
            gl.bindBuffer(gl.ARRAY_BUFFER, vbo);
            gl.enableVertexAttribArray(0);
            gl.vertexAttribPointer(0, 2, gl.FLOAT, false, 16, 0);
            gl.enableVertexAttribArray(1);
            gl.vertexAttribPointer(1, 2, gl.FLOAT, false, 16, 8);
        }
        return lazyLightVao;
    }
    function getLightVbo() {
        if (!lazyLightVbo) lazyLightVbo = gl.createBuffer();
        return lazyLightVbo;
    }

    // Shadow-volume geometry: positions only (vec2, 8-byte stride).
    function getShadowVao() {
        if (!lazyShadowVao) {
            lazyShadowVao = gl.createVertexArray();
            gl.bindVertexArray(lazyShadowVao);
            const vbo = getShadowVbo();
            gl.bindBuffer(gl.ARRAY_BUFFER, vbo);
            gl.enableVertexAttribArray(0);
            gl.vertexAttribPointer(0, 2, gl.FLOAT, false, 8, 0);
        }
        return lazyShadowVao;
    }
    function getShadowVbo() {
        if (!lazyShadowVbo) lazyShadowVbo = gl.createBuffer();
        return lazyShadowVbo;
    }

    // GradientCircleMask quad: positions only (vec2).
    function getCmaskVao() {
        if (!lazyCmaskVao) {
            lazyCmaskVao = gl.createVertexArray();
            gl.bindVertexArray(lazyCmaskVao);
            gl.bindBuffer(gl.ARRAY_BUFFER, getCmaskVbo());
            gl.enableVertexAttribArray(0);
            gl.vertexAttribPointer(0, 2, gl.FLOAT, false, 8, 0);
        }
        return lazyCmaskVao;
    }
    function getCmaskVbo() {
        if (!lazyCmaskVbo) lazyCmaskVbo = gl.createBuffer();
        return lazyCmaskVbo;
    }

    // ---- cached tile layer (instance geometry; rebuilt only when the camera moves / on refresh) ----
    function getTileVao() {
        if (!tileVao) {
            tileVao = gl.createVertexArray();
            gl.bindVertexArray(tileVao);
            gl.bindBuffer(gl.ARRAY_BUFFER, getTileVbo());
            gl.enableVertexAttribArray(0);
            gl.vertexAttribPointer(0, 2, gl.FLOAT, false, 32, 0);
            gl.enableVertexAttribArray(1);
            gl.vertexAttribPointer(1, 2, gl.FLOAT, false, 32, 8);
            gl.enableVertexAttribArray(2);
            gl.vertexAttribPointer(2, 4, gl.FLOAT, false, 32, 16);
        }
        return tileVao;
    }
    function getTileVbo() {
        if (!tileVbo) tileVbo = gl.createBuffer();
        return tileVbo;
    }

    // Draws the cached tile layer in ONE draw call (respecting the light span state).
    function drawTileLayer() {
        if (!tileVertCount) return;
        const t = textures[tileAtlasTex];
        if (!t) return;
        // The cached layer stores FBO-time WHITE-tinted geometry; it is only correct when the
        // per-pixel lightmap is actually available. If we're inside a lit span but the light FBO is
        // not ready (broken/after a resize), skip it rather than paint the whole floor white.
        if (litActive && !lightReady) return;
        flushBatch();
        gl.useProgram(texProgram);
        // drawTexBatch always sets uScreenSize; this signed layer must too (it is consumed by the
        // fragment shader's lightmap sampling — a stale value after a resize would shift it).
        gl.uniform2f(uScreenSizeLoc, canvas.width, canvas.height);
        gl.activeTexture(gl.TEXTURE0);
        gl.bindTexture(gl.TEXTURE_2D, t.tex);
        gl.uniform1i(uTexLoc, 0);
        if ((litActive && lightReady) && !uiCacheActive) {
            gl.activeTexture(gl.TEXTURE1);
            gl.bindTexture(gl.TEXTURE_2D, lightTex);
            gl.uniform1i(uLightOnLoc, 1);
            gl.uniform1i(uLightTexLoc, 1);
            gl.activeTexture(gl.TEXTURE0);
        } else {
            gl.uniform1i(uLightOnLoc, 0);
        }
        gl.bindVertexArray(getTileVao());
        gl.bindBuffer(gl.ARRAY_BUFFER, getTileVbo());
        gl.drawArrays(gl.TRIANGLES, 0, tileVertCount);
        statDrawCalls++;
    }

    // Forward browser input to the .NET side (engine input pipeline).
    // Text-input plumbing (shared with textInputStart/textInputStop below): the engine needs browser
    // text events (beforeinput/input) which only fire on a FOCUSED editable element. We keep a hidden
    // offscreen <input> that is focused at all times (re-focused after any click that would blur it,
    // since the game canvas is not focusable) so typing/IME/paste always flow to the engine.
    let hid = null;
    function focusText() {
        if (!hid) return;
        try { hid.focus({ preventScroll: true }); } catch (e) { try { hid.focus(); } catch (e2) {} }
    }
    function blurText() {
        // Intentionally keep focus; the hidden input must stay focused for text events to flow.
    }

    function initInput() {
        const DN = (m, ...args) => { try { if (window.DotNet) DotNet.invokeMethodAsync("SSMV.WebClient", m, ...args); } catch (e) { console.error("SSMVWebGL: input " + m + " failed", e); } };
        // The render canvas is CSS-stretched to the window but the C# renderer works in a fixed
        // 1280x720 logical space; scale pointer coordinates so clicks/hover land on the right control.
        const toGame = (e) => {
            // Use the canvas backing store and its actual CSS box; this stays correct even if the
            // canvas is scaled/letterboxed by CSS.
            const rect = canvas.getBoundingClientRect();
            const w = canvas.width || 1280;
            const h = canvas.height || 720;
            const x = rect.width > 0 ? (e.clientX - rect.left) / rect.width * w : e.clientX;
            const y = rect.height > 0 ? (e.clientY - rect.top) / rect.height * h : e.clientY;
            return [Math.round(x), Math.round(y)];
        };

        hid = document.createElement("input");
        hid.setAttribute("autocomplete", "off");
        hid.setAttribute("autocorrect", "off");
        hid.setAttribute("spellcheck", "false");
        hid.style.cssText = "position:fixed;left:0;top:0;width:1px;height:1px;opacity:0;border:0;padding:0;z-index:-1;";
        document.body.appendChild(hid);
        // Any click lands on the (non-focusable) canvas or an engine-drawn control and would blur the
        // hidden input, killing text events. Re-focus it immediately (invisible, harmless).
        hid.addEventListener("blur", function () {
            setTimeout(function () {
                if (document.body.contains(hid)) focusText();
            }, 0);
        });

        window.addEventListener("keydown", (e) => {
            if (e.key === "F12") return;
            DN("OnKey", e.key, e.repeat, e.altKey, e.ctrlKey, e.shiftKey, e.metaKey, false, e.location || 0);
            // Printable characters (and space) must reach the focused hidden input so the browser
            // emits beforeinput/text events (which forward the typed text to the engine). Everything
            // else (Backspace nav, Tab focus-steal, browser shortcuts) is prevented.
            if (e.key.length === 1 && !e.ctrlKey && !e.metaKey && !e.altKey)
                return;
            e.preventDefault();
        });
        window.addEventListener("keyup", (e) => {
            if (e.key === "F12") return;
            DN("OnKey", e.key, false, e.altKey, e.ctrlKey, e.shiftKey, e.metaKey, true, e.location || 0);
            if (e.key.length === 1 && !e.ctrlKey && !e.metaKey && !e.altKey)
                return;
            e.preventDefault();
        });
        window.addEventListener("mousemove", (e) => { const [x, y] = toGame(e); DN("OnMouseMove", x, y); });
        window.addEventListener("mousedown", (e) => { const [x, y] = toGame(e); DN("OnMouseButton", e.button, false, x, y); });
        window.addEventListener("mouseup", (e) => { const [x, y] = toGame(e); DN("OnMouseButton", e.button, true, x, y); });
        // Suppress the browser context menu so right-click is game input (the game handles it).
        window.addEventListener("contextmenu", (e) => e.preventDefault());
        // Wheel: the browser reports deltaY>0 as scrolling DOWN, but the engine (mirroring the
        // desktop SDL convention) expects delta.Y>0 as scrolling UP — so negate only the vertical
        // axis. Horizontal is already in the engine's convention (deltaX>0 = scroll right = SDL).
        window.addEventListener("wheel", (e) => { const [x, y] = toGame(e); DN("OnWheel", e.deltaX, -e.deltaY, x, y); }, { passive: true });
        // Text input (typing into line edits / chat). beforeinput fires on the focused element (the
        // hidden input) and bubbles to window; handle it once at the deepest/focused target to avoid
        // double-insertion.
        const onBeforeInput = (e) => {
            if (e.defaultPrevented) return;
            if (e.target !== hid) return; // the forestalled hidden input handles its own events
            if (e.data && e.inputType === "insertText") {
                e.preventDefault();
                DN("OnText", e.data);
            }
        };
        hid.addEventListener("beforeinput", onBeforeInput);
        // A non-hidden focus source (paranoia fallback) — still forward text, but don't double it.
        window.addEventListener("beforeinput", (e) => {
            if (e.target === hid) return;
            if (e.data && e.inputType === "insertText") DN("OnText", e.data);
        });

        // Start with the hidden input focused so text events flow even before the engine opens a
        // text-input session (the engine's TextInputStart/Stop will still manage it correctly).
        focusText();
    }

    // Create/overwrite a texture from an RGBA byte array.
    function createTexture(id, w, h, data) {
        if (!gl) { pendingTexOps.push(["create", id, w, h, data]); return; }
        if (w <= 0 || h <= 0) throw new Error("bad texture size " + w + "x" + h);
        let t = textures[id] ? textures[id].tex : null;
        if (!t) {
            t = gl.createTexture();
            textures[id] = { tex: t, w: w, h: h };
        }
        gl.activeTexture(gl.TEXTURE0);
        gl.bindTexture(gl.TEXTURE_2D, t);
        gl.pixelStorei(gl.UNPACK_FLIP_Y_WEBGL, true);
        gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, w, h, 0, gl.RGBA, gl.UNSIGNED_BYTE, data);
        // NEAREST matches the desktop renderer (pixel-art sprites/tiles). LINEAR blurred every
        // texture when the camera was zoomed and bled adjacent atlas cells into each other (the
        // thin line drawn over character heads at max zoom).
        gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.NEAREST);
        gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.NEAREST);
        gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
        gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
    }

    function updateTexture(id, x, y, w, h, data) {
        if (!gl) { pendingTexOps.push(["update", id, x, y, w, h, data]); return; }
        const t = textures[id];
        if (!t) return;
        gl.activeTexture(gl.TEXTURE0);
        gl.bindTexture(gl.TEXTURE_2D, t.tex);
        gl.pixelStorei(gl.UNPACK_FLIP_Y_WEBGL, true);
        gl.texSubImage2D(gl.TEXTURE_2D, 0, x, y, w, h, gl.RGBA, gl.UNSIGNED_BYTE, data);
    }

    function deleteTexture(id) {
        if (!gl) { pendingTexOps.push(["delete", id]); return; }
        const t = textures[id];
        if (t) { gl.deleteTexture(t.tex); delete textures[id]; }
    }

    function flushPendingTexOps() {
        if (!gl) return;
        for (const op of pendingTexOps) {
            const k = op[0];
            if (k === "create") createTexture(op[1], op[2], op[3], op[4]);
            else if (k === "update") updateTexture(op[1], op[2], op[3], op[4], op[5], op[6]);
            else if (k === "delete") deleteTexture(op[1]);
        }
        pendingTexOps.length = 0;
    }

    // ---- binary command parsing (batched) ----
    // Bytes per opcode (0 = no args); used to guarantee forward progress if a case throws.
    // 17 (csb) is var-length; 18-20 (ui cache ops) carry no args; 21 (cmask) carries 17 floats.
    const OP_ARGS_BYTES = [0, 16, 0, 32, 52, 84, 48, 16, 0, 12, 52, 0, 0, 0, 0, 0, 8, 0, 0, 0, 0, 68];

    // Per-frame diagnostic counters (exposed via getFrameStats for the perf harness).
    let statDrawCalls = 0, statBatched = 0, statOpaque = 0;
    let statLastFrames = { drawCalls: 0, batchedQuads: 0, opaqueOps: 0 };
    // Last light-span state (diagnostic: confirms whether the FBO lighting path actually ran).
    let lightDiag = { ready: false, lit: false, lights: 0 };

    // ---- profiler (whole render loop, JS side) ----
    // winFrame = time the JS main thread is blocked inside OnFrame (includes C# game sim + render +
    // JSInterop marshalling + execBinary). FPS/missed-frame counts come from the rAF dt. The exec /
    // light / shadow numbers are sub-parts of winFrame (nested; do NOT sum).
    let prof = {
        f: 0, dtSum: 0, winMs: 0, winMax: 0, over: 0,
        execMs: 0, execMax: 0,
        lightMs: 0, shadowMs: 0,
        stepCount: 0,
    };
    let profAcc = { f: 0, dtSum: 0, winMs: 0, winMax: 0, over: 0, execMs: 0, execMax: 0, lightMs: 0, shadowMs: 0, stepCount: 0, stepWall0: 0, skipBusy: 0 };
    let timing = null;
    let _ex0 = 0, _lp0 = 0, _sh0 = 0;

    function profTickFrame() {
        const t0 = performance.now();
        return t0;
    }
    function profEndFrame(t0) {
        const d = performance.now() - t0;
        prof.winMs += d;
        if (d > prof.winMax) prof.winMax = d;
    }
    function profLogIfDue() {
        prof.f++;
        if (prof.f < 120) return;
        const a = profAcc;
        const n = prof.f;
        const wallS = (performance.now() - a.stepWall0) / 1000.0;
        const realFps = wallS > 0.001 ? Math.round(a.stepCount / wallS * 10) / 10 : -1;
        const skipPct = a.stepCount > 0 ? Math.round(a.skipBusy / a.stepCount * 100) : 0;
        timing = {
            frames: n,
            realFps: realFps,
            winAvgMs: Math.round(a.winMs / n * 100) / 100,
            winMaxMs: Math.round(a.winMax * 100) / 100,
            skipPctWhileFrameBusy: skipPct,
            execAvgMs: Math.round(a.execMs / n * 100) / 100,
            execMaxMs: Math.round(a.execMax * 100) / 100,
            lightAvgMs: Math.round(a.lightMs / n * 100) / 100,
            shadowAvgMs: Math.round(a.shadowMs / n * 100) / 100,
        };
        console.log("[prof] JS frames=" + n +
            " realFps=" + realFps +
            " winAvg=" + Math.round(a.winMs / n * 100) / 100 + "ms max=" + Math.round(a.winMax * 100) / 100 +
            " execAvg=" + Math.round(a.execMs / n * 100) / 100 + "ms max=" + Math.round(a.execMax * 100) / 100 +
            " lightAvg=" + Math.round(a.lightMs / n * 100) / 100 +
            " shadowAvg=" + Math.round(a.shadowMs / n * 100) / 100 +
            " skipWhileBusy=" + skipPct + "%");
        profAcc.f = 0; profAcc.dtSum = 0; profAcc.winMs = 0; profAcc.winMax = 0; profAcc.over = 0;
        profAcc.execMs = 0; profAcc.execMax = 0; profAcc.lightMs = 0; profAcc.shadowMs = 0;
        profAcc.stepCount = 0; profAcc.stepWall0 = 0; profAcc.skipBusy = 0;
        prof.f = 0; prof.dtSum = 0; prof.winMs = 0; prof.winMax = 0; prof.over = 0;
        prof.execMs = 0; prof.execMax = 0; prof.lightMs = 0; prof.shadowMs = 0;
        prof.stepCount = 0;
    }

    function execBinary(bytes, offset, length) {
        if (!gl || bytes == null || bytes.byteLength === 0) return;
        _ex0 = performance.now();
        const offBase = (offset | 0) >= 0 ? (offset | 0) : 0;
        const maxLen = bytes.byteLength - offBase;
        const effLen = (length === undefined || length === null) ? maxLen : Math.min(length, maxLen);
        if (offBase >= bytes.byteLength || effLen <= 0) return;

        // throttled heartbeat so headless runs can be diagnosed
        frameCount += 1;
        if (frameCount % 120 === 1) {
            let heap = -1;
            try { if (typeof Module !== "undefined" && Module.HEAPU8) heap = Module.HEAPU8.buffer.byteLength; } catch (e) {}
            console.log("SSMVWebGL exec frames: " + frameCount + " heapBytes=" + heap + " textures=" + Object.keys(textures).length + " pendingTex=" + pendingTexOps.length);
        }

        const dv = new DataView(bytes.buffer, bytes.byteOffset + offBase, effLen);
        let off = 0;
        while (off < effLen) {
            const start = off;
            const op = dv.getUint8(off);
            off += 1;
            try {
                switch (op) {
                    case 1: // "sc": clearColor
                        flushBatch();
                        gl.clearColor(dv.getFloat32(off, true), dv.getFloat32(off + 4, true), dv.getFloat32(off + 8, true), dv.getFloat32(off + 12, true));
                        off += 16;
                        break;
                    case 2: // "cl": clear
                        flushBatch();
                        // Defensive: a world pass that aborted before "lightend" must never make
                        // the next frame's UI sample a stale lightmap, and UI/FOV state from the
                        // previous frame must not clip or stencil-mask this frame's world.
                        litActive = false;
                        pendingLights = [];
                        pendingAmbient = [1, 1, 1];
                        pendingOccluders = [];
                        gl.disable(gl.SCISSOR_TEST);
                        gl.disable(gl.STENCIL_TEST);
                        gl.colorMask(true, true, true, true);
                        gl.stencilMask(0xFF);
                        gl.enable(gl.BLEND);
                        gl.blendFunc(gl.SRC_ALPHA, gl.ONE_MINUS_SRC_ALPHA);
                        gl.clear(gl.COLOR_BUFFER_BIT | gl.DEPTH_BUFFER_BIT | gl.STENCIL_BUFFER_BIT);
                        break;
                    case 3: { // "quad": solid quad (x,y,scale,rot,r,g,b,a) — legacy test scene
                        const px = dv.getFloat32(off, true), py = dv.getFloat32(off + 4, true);
                        const scale = dv.getFloat32(off + 8, true), rot = dv.getFloat32(off + 12, true);
                        const c = Math.cos(rot), s = Math.sin(rot);
                        const corners = [[-0.5, -0.5], [0.5, -0.5], [-0.5, 0.5], [0.5, 0.5]].map(
                            ([x, y]) => [(c * x - s * y) * scale + px, (s * x + c * y) * scale + py]);
                        beginSolidRun();
                        addSolid(corners[0], corners[1], corners[2], corners[3],
                            dv.getFloat32(off + 16, true), dv.getFloat32(off + 20, true), dv.getFloat32(off + 24, true), dv.getFloat32(off + 28, true));
                        statBatched++;
                        off += 32;
                        break;
                    }
                    case 4: { // "tex": textured quad (id,x,y,scale,rot,u0,v0,u1,v1,r,g,b,a)
                        const id = Math.trunc(dv.getFloat32(off, true));
                        const t = textures[id];
                        if (t) {
                            const px = dv.getFloat32(off + 4, true), py = dv.getFloat32(off + 8, true);
                            const scale = dv.getFloat32(off + 12, true), rot = dv.getFloat32(off + 16, true);
                            const u0 = dv.getFloat32(off + 20, true), v0 = dv.getFloat32(off + 24, true);
                            const u1 = dv.getFloat32(off + 28, true), v1 = dv.getFloat32(off + 32, true);
                            const c = Math.cos(rot), s = Math.sin(rot);
                            const corners = [[-0.5, -0.5], [0.5, -0.5], [-0.5, 0.5], [0.5, 0.5]].map(
                                ([x, y]) => [(c * x - s * y) * scale + px, (s * x + c * y) * scale + py]);
                            // UV mapping copied verbatim from the previous drawTexQuadUV: BL(u0,v1) BR(u1,v1) TL(u0,v0) TR(u1,v0)
                            beginTexRun(id);
                            addTex(corners[0], corners[1], corners[2], corners[3],
                                u0, v1, u1, v1, u0, v0, u1, v0,
                                dv.getFloat32(off + 36, true), dv.getFloat32(off + 40, true), dv.getFloat32(off + 44, true), dv.getFloat32(off + 48, true));
                        }
                        off += 52;
                        break;
                    }
                    case 5: // "tq": textured quad, per-corner pos + uv + color
                        drawTq(op, dv, off);
                        off += 84;
                        break;
                    case 6: // "rq": solid quad, per-corner pos + color
                        drawRq(op, dv, off);
                        off += 48;
                        break;
                    case 7: { // "scissor": enable (screen px, top-left origin)
                        flushBatch();
                        const x = dv.getFloat32(off, true), y = dv.getFloat32(off + 4, true), w = dv.getFloat32(off + 8, true), h = dv.getFloat32(off + 12, true);
                        const sy = canvas.height - (y + h);
                        gl.enable(gl.SCISSOR_TEST);
                        gl.scissor(Math.max(0, x), Math.max(0, sy), w, h);
                        off += 16;
                        break;
                    }
                    case 8: // "noscissor"
                        flushBatch();
                        gl.disable(gl.SCISSOR_TEST);
                        break;
                    case 9: // "ambient": light FBO clear colour (r,g,b)
                        pendingAmbient = [dv.getFloat32(off, true), dv.getFloat32(off + 4, true), dv.getFloat32(off + 8, true)];
                        off += 12;
                        break;
                    case 10: // "light": additive point light (ndcX,ndcY,radiusPx,range,r,g,b,falloff,curve,castShadows,maskTexId,maskRot,hasMask)
                        pendingLights.push({
                            nx: dv.getFloat32(off, true), ny: dv.getFloat32(off + 4, true),
                            rad: dv.getFloat32(off + 8, true),
                            range: dv.getFloat32(off + 12, true),
                            r: dv.getFloat32(off + 16, true), g: dv.getFloat32(off + 20, true), b: dv.getFloat32(off + 24, true),
                            falloff: dv.getFloat32(off + 28, true),
                            curve: dv.getFloat32(off + 32, true),
                            castShadows: dv.getFloat32(off + 36, true) > 0.5,
                            maskId: Math.trunc(dv.getFloat32(off + 40, true)),
                            maskRot: dv.getFloat32(off + 44, true),
                            hasMask: dv.getFloat32(off + 48, true) > 0.5,
                        });
                        off += 52;
                        break;
                    case 11: // "lightbegin"
                        runLightPass();
                        break;
                    case 12: // "lightend"
                        endLightPass();
                        break;
                    case 13: { // "occl": occluder polygons (var-length: int32 nbytes + float payload)
                        const nbytes = dv.getInt32(off, true);
                        if (nbytes < 0 || off + 4 + nbytes > effLen) {
                            console.error("SSMVWebGL: occl payload out of range (nbytes=" + nbytes + ")");
                            off = effLen;
                            break;
                        }
                        let p = off + 4;
                        const end = p + nbytes;
                        const npolys = dv.getFloat32(p, true); p += 4;
                        const polys = [];
                        for (let i = 0; i < npolys && p < end; i++) {
                            const k = dv.getFloat32(p, true); p += 4;
                            const mask = dv.getFloat32(p, true); p += 4;
                            const verts = [];
                            for (let v = 0; v < k; v++) {
                                verts.push([dv.getFloat32(p, true), dv.getFloat32(p + 4, true)]);
                                p += 8;
                            }
                            polys.push({ v: verts, mask: mask | 0 });
                        }
                        pendingOccluders = polys;
                        off += 4 + nbytes;
                        break;
                    }
                    case 14: { // "tileupload": cached tile instance geometry (var-length)
                        const nbytes = dv.getInt32(off, true);
                        const p = off + 4;
                        const atlasId = Math.trunc(dv.getFloat32(p, true));
                        const nFloat = (nbytes - 4) / 4;
                        const verts = new Float32Array(nFloat);
                        for (let i = 0; i < nFloat; i++) verts[i] = dv.getFloat32(p + 4 + i * 4, true);
                        gl.bindBuffer(gl.ARRAY_BUFFER, getTileVbo());
                        gl.bufferData(gl.ARRAY_BUFFER, verts, gl.STATIC_DRAW);
                        tileVertCount = nFloat / 8; // 8 floats per vertex
                        tileAtlasTex = atlasId;
                        off += 4 + nbytes;
                        drawTileLayer(); // draw this (rebuilt) layer now so the rebuild frame isn't empty
                        break;
                    }
                    case 15: // "tiledraw": re-draw the cached tile layer
                        drawTileLayer();
                        break;
                    case 16: // "fov": eye NDC x,y -> darken everything occluded from the eye
                        runFovPass(dv.getFloat32(off, true), dv.getFloat32(off + 4, true));
                        off += 8;
                        break;
                    case 17: { // "csb": batched textured world quads (var-length) — instanced world pass
                        // Payload: [int32 nbytes][float texId][then 20 floats/quad: 8 pos + 8 uv + 4 color].
                        // The C# world pass accumulates contiguous same-texture runs of world quads and
                        // sends each run as ONE command instead of one "tq" per quad, so this handler
                        // bulk-appends into the shared tex vertex buffer (no per-quad parse / array
                        // allocation). Draw order + light-span state are identical to the per-quad stream
                        // because the run lands in the same texVerts run the immediate "tq" commands use
                        // (flushed at "lightend" with litActive still true).
                        const nbytes = dv.getInt32(off, true);
                        const p = off + 4;
                        if (nbytes < 0 || p + nbytes > effLen) {
                            console.error("SSMVWebGL: csb payload out of range (nbytes=" + nbytes + ")");
                            off = effLen;
                            break;
                        }
                        off += 4 + nbytes;
                        const csbTexId = Math.trunc(dv.getFloat32(p, true));
                        const nQuads = (nbytes - 4) / 80; // 80 bytes / quad (20 floats)
                        if (!textures[csbTexId]) { statOpaque++; break; }
                        if (nQuads < 1) break;
                        beginTexRun(csbTexId);
                        appendTexRunBulk(dv, p + 4, nQuads);
                        break;
                    }
                    case 18: // "uicacb": begin chrome re-bake into the UI cache FBO
                        uiCacheBegin();
                        break;
                    case 19: // "uicace": end chrome re-bake, blit the cache to the main framebuffer
                        uiCacheEnd();
                        break;
                    case 20: // "uicabl": blit the cached chrome over the main framebuffer
                        uiCacheBlit();
                        break;
                    case 21: { // "cmask": GradientCircleMask vignette (DamageOverlay)
                        flushBatch();
                        const ca = [dv.getFloat32(off, true), dv.getFloat32(off + 4, true)];
                        const cb = [dv.getFloat32(off + 8, true), dv.getFloat32(off + 12, true)];
                        const cc = [dv.getFloat32(off + 16, true), dv.getFloat32(off + 20, true)];
                        const cd = [dv.getFloat32(off + 24, true), dv.getFloat32(off + 28, true)];
                        const cr = dv.getFloat32(off + 32, true), cg = dv.getFloat32(off + 36, true), cb2 = dv.getFloat32(off + 40, true);
                        const ct = dv.getFloat32(off + 44, true);
                        const ci = dv.getFloat32(off + 48, true), cim = dv.getFloat32(off + 52, true);
                        const co = dv.getFloat32(off + 56, true), com = dv.getFloat32(off + 60, true);
                        const cao = dv.getFloat32(off + 64, true);
                        gl.useProgram(cmaskProgram);
                        gl.bindVertexArray(getCmaskVao());
                        gl.bindBuffer(gl.ARRAY_BUFFER, getCmaskVbo());
                        gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([
                            ca[0], ca[1], cb[0], cb[1], cc[0], cc[1],
                            cb[0], cb[1], cd[0], cd[1], cc[0], cc[1],
                        ]), gl.DYNAMIC_DRAW);
                        gl.uniform3f(uCmaskColorLoc, cr, cg, cb2);
                        gl.uniform1f(uCmaskTimeLoc, ct);
                        gl.uniform1f(uCmaskInnerLoc, ci);
                        gl.uniform1f(uCmaskInnerMaxLoc, cim);
                        gl.uniform1f(uCmaskOuterLoc, co);
                        gl.uniform1f(uCmaskOuterMaxLoc, com);
                        gl.uniform1f(uCmaskAlphaOuterLoc, cao);
                        gl.uniform2f(uCmaskScreenSizeLoc, canvas.width, canvas.height);
                        gl.drawArrays(gl.TRIANGLES, 0, 6);
                        statDrawCalls++;
                        off += 68;
                        break;
                    }
                    default:
                        console.warn("SSMVWebGL: unknown binary op " + op);
                        // Unknown op: skip its args blob based on the table so we never wedge the loop.
                        off = start + 1 + (OP_ARGS_BYTES[op] || 0);
                }
            } catch (e) {
                console.error("SSMVWebGL: op " + op + " failed: " + e);
                // Guarantee forward progress even if a case threw mid-parse.
                off = Math.max(off, start + 1 + (OP_ARGS_BYTES[op] || 0));
            }
        }
        // One flush per incoming batch: the C# side sends one batch per frame (chunks are command
        // boundaries), so batching stays intact while ordering is guaranteed.
        flushBatch();
        statLastFrames = { drawCalls: statDrawCalls, batchedQuads: statBatched, opaqueOps: statOpaque, light: lightDiag, timing: timing };
        statDrawCalls = 0; statBatched = 0; statOpaque = 0;
        lightDiag = { ready: lightReady, lit: false, lights: 0, ambient: lightDiag.ambient };
        const exD = performance.now() - _ex0;
        prof.execMs += exD;
        if (exD > prof.execMax) prof.execMax = exD;
        profAcc.execMs += exD;
        if (exD > profAcc.execMax) profAcc.execMax = exD;
    }

    // ---- zero-copy interop channel ----
    // The C# renderer writes its command stream into a pinned array in the mono-wasm heap; when wasm
    // threads are enabled that heap is backed by a SharedArrayBuffer, so JS can read it directly via
    // the emscripten Module.HEAP8 view — no per-frame byte[] marshalling copy (the dominant "flush"
    // cost). execBinary only reads {buffer,byteOffset,byteLength}, so we feed it a view over the
    // wasm heap. The module/buffer must be re-fetched on every call because wasm memory can grow,
    // and the emscripten module is reached through getDotnetRuntime(0).Module (NOT a global Module).
    function heap8Array() {
        try {
            const rt = getDotnetRuntime(0);
            const mod = rt && rt.Module;
            return (mod && mod.HEAP8) ? mod.HEAP8 : null;
        } catch (e) {
            return null;
        }
    }

    function execMemory(addr, length) {
        if (!gl || !length) return false;
        const h = heap8Array();
        if (!h) return false;
        try {
            const b = h.buffer;
            if (addr + length > b.byteLength) {
                console.error("SSMVWebGL: execMemory out of range addr=" + addr + " len=" + length + " heaplen=" + b.byteLength);
                return false;
            }
            execBinary({ buffer: b, byteOffset: addr, byteLength: length });
            return true;
        } catch (e) {
            console.error("SSMVWebGL: execMemory failed: " + e);
            return false;
        }
    }

    // Reads a uint32 at the given heap offset (for the address-calibration self-test); returns the
    // numeric value or -1 if the heap/module is unreachable.
    function readHeap(addr) {
        const h = heap8Array();
        if (!h) return -1;
        try {
            const b = h.buffer;
            if (addr + 4 > b.byteLength) return -2;
            return new DataView(b, addr, 4).getUint32(0, true);
        } catch (e) {
            return -3;
        }
    }

    // Scans the wasm heap (bounded, 4-byte steps, early exit) for the sentinel the C# side wrote,
    // returning the real byte offset (or a negative error code). Used ONCE at boot to calibrate the
    // C# pinned-array address -> Module.HEAP8 offset delta when the direct read does not match.
    function findSentinel(expected, cap) {
        const h = heap8Array();
        if (!h) return -3;
        try {
            const b = h.buffer;
            const limit = Math.min(cap || (128 << 20), b.byteLength - 4);
            const dv = new DataView(b);
            expected = expected >>> 0;
            for (let off = 0; off <= limit; off += 4) {
                if ((dv.getUint32(off, true) >>> 0) === expected) return off;
            }
            return -2;
        } catch (e) {
            return -1;
        }
    }

    function beginTexRun(id) {
        if (batchKind === "tex" && batchTexId === id) return;
        flushBatch();
        batchKind = "tex";
        batchTexId = id;
    }

    function beginSolidRun() {
        if (batchKind === "solid") return;
        flushBatch();
        batchKind = "solid";
    }

    // "tq": texId, corners (x0,y0)(x1,y1)(x2,y2)(x3,y3), uv in the same order, then r,g,b,a.
    // Binary layout (float32 LE): texId@0, 8 pos@4, 8 uv@36, 4 color@68.
    function drawTq(op, dv, off) {
        const id = Math.trunc(dv.getFloat32(off, true));
        const t = textures[id];
        if (!t) { statOpaque++; return; }
        beginTexRun(id);
        const p = [];
        const uv = [];
        for (let k = 0; k < 4; k++) {
            p.push([dv.getFloat32(off + 4 + k * 8, true), dv.getFloat32(off + 4 + k * 8 + 4, true)]);
            uv.push([dv.getFloat32(off + 36 + k * 8, true), dv.getFloat32(off + 36 + k * 8 + 4, true)]);
        }
        addTex(p[0], p[1], p[2], p[3],
            uv[0][0], uv[0][1], uv[1][0], uv[1][1], uv[2][0], uv[2][1], uv[3][0], uv[3][1],
            dv.getFloat32(off + 68, true), dv.getFloat32(off + 72, true), dv.getFloat32(off + 76, true), dv.getFloat32(off + 80, true));
        statBatched++;
    }

    // "rq": solid quad, per-corner pos, then color. Binary layout: 8 pos@0, 4 color@32.
    function drawRq(op, dv, off) {
        const p = [];
        for (let k = 0; k < 4; k++) {
            p.push([dv.getFloat32(off + k * 8, true), dv.getFloat32(off + k * 8 + 4, true)]);
        }
        beginSolidRun();
        addSolid(p[0], p[1], p[2], p[3],
            dv.getFloat32(off + 32, true), dv.getFloat32(off + 36, true), dv.getFloat32(off + 40, true), dv.getFloat32(off + 44, true));
        statBatched++;
    }

    async function fetchBytes(url) {
        const r = await fetch(url);
        if (!r.ok) {
            throw new Error("fetch failed " + r.status + " " + url);
        }
        const buf = await r.arrayBuffer();
        return new Uint8Array(buf);
    }

    // Progress-reporting variant of fetchBytes: streams the body and updates the boot progress
    // bar (setLoadProgress) as bytes arrive. Returns the whole payload like fetchBytes. Used for
    // the large content pack so the player sees real download progress instead of a black screen.
    async function fetchBytesProgress(url, label) {
        const r = await fetch(url);
        if (!r.ok) {
            throw new Error("fetch failed " + r.status + " " + url);
        }
        const total = Number(r.headers.get("Content-Length") || 0);
        const body = r.body;
        // No streaming support / unknown length: show the (indeterminate) scan while downloading.
        if (!body || !total) {
            setLoadIndeterminate(label);
            const buf = await r.arrayBuffer();
            return new Uint8Array(buf);
        }
        const reader = body.getReader();
        const chunks = [];
        let received = 0;
        for (;;) {
            const { done, value } = await reader.read();
            if (done) break;
            chunks.push(value);
            received += value.byteLength;
            // Download occupies the 8..45% portion of the overall boot timeline (percentages).
            const pct = 0.08 + 0.37 * (received / total);
            setLoadProgress(pct * 100, label + " (" + fmtBytes(received) + " / " + fmtBytes(total) + ")");
        }
        const out = new Uint8Array(received);
        let off = 0;
        for (const c of chunks) {
            out.set(c, off);
            off += c.byteLength;
        }
        return out;
    }

    function fmtBytes(n) {
        if (n < 1048576) return (n / 1024).toFixed(0) + " KB";
        return (n / 1048576).toFixed(1) + " MB";
    }

    // ---- glyph rasterizer -------------------------------------------------
    // Registered font faces (game fonts loaded as browser FontFace so canvas can render them).
    const fontFaces = {};
    function registerFont(name, bytes) {
        if (fontFaces[name]) return true;
        try {
            const face = new FontFace(name, bytes);
            // async load continues in the background; canvas falls back to a default font until ready
            face.load().then(() => {
                document.fonts.add(face);
                fontFaces[name] = face;
            }).catch((e) => {
                console.error("SSMVWebGL: font load failed " + name + ": " + e);
            });
            return true;
        } catch (e) {
            console.error("SSMVWebGL: font register failed " + name + ": " + e);
            return false;
        }
    }

    // Rasterize a single code point to RGBA bytes at given px size.
    // Header: [w,u32][h,u32][bearingX,i32][bearingY,i32][advance,u32] then rgba...
    // bearingX = horizontal offset from the pen origin (glyph left bearing),
    // bearingY = vertical distance from the baseline UP to the top of the glyph bitmap,
    // advance  = the true advance width of the rune (canvas measureText width).
    // These let the engine position every glyph on a shared baseline with proportional spacing
    // (the old header had only w/h and a constant bearing made glyphs sit at random heights).
    function rasterGlyph(font, text, px) {
        // Only rasterize with the REAL registered face. If the FontFace has not finished its async
        // load() yet, canvas would silently fall back to the browser default font — and the caller
        // (C# glyph cache) would cache those wrong pixels permanently, permanently mixing fallback
        // glyphs into the game font (looked like random bold characters / shifted glyphs).
        // Return an empty payload instead: the C# side treats that as "not ready", does not cache,
        // and retries next frame. Generic families (e.g. the "sans-serif" test path) skip the gate.
        if (font.startsWith("ssmv-") && !fontFaces[font])
            return "";
        const tmp = document.createElement("canvas");
        tmp.width = 2;
        tmp.height = 2;
        const ctx = tmp.getContext("2d");
        const fontStr = Math.max(1, Math.round(px)) + "px " + font;
        ctx.font = fontStr;
        // First measure to know actual extents and the advance width.
        const m = ctx.measureText(text);
        const advance = Math.max(1, Math.round(m.width));
        const gw = advance + 8;
        const gh = Math.max(8, Math.ceil(px * 1.6));
        const tmp2 = document.createElement("canvas");
        tmp2.width = gw;
        tmp2.height = gh;
        const ctx2 = tmp2.getContext("2d");
        ctx2.clearRect(0, 0, gw, gh);
        ctx2.font = fontStr;
        ctx2.textBaseline = "alphabetic";
        ctx2.fillStyle = "rgb(255,255,255)";
        // Pen origin is (4, baseline); glyph origin sits at x=4, baseline at Math.round(px)+6.
        ctx2.fillText(text, 4, Math.round(px) + 6);
        const img = ctx2.getImageData(0, 0, gw, gh);
        // Trim to visible bounds
        const data = img.data;
        let minX = gw, minY = gh, maxX = -1, maxY = -1;
        for (let y = 0; y < gh; y++) {
            for (let x = 0; x < gw; x++) {
                const a = data[(y * gw + x) * 4 + 3];
                if (a > 8) {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        }
        if (maxX < 0) {
            const hdr = new Uint8Array(20);
            new DataView(hdr.buffer).setUint32(0, 1, true);
            new DataView(hdr.buffer).setUint32(4, 1, true);
            new DataView(hdr.buffer).setInt32(8, 0, true);
            new DataView(hdr.buffer).setInt32(12, 0, true);
            new DataView(hdr.buffer).setUint32(16, advance, true);
            const kit = new Uint8Array(20 + 4);
            kit.set(hdr);
            let bin2 = "";
            for (let i = 0; i < kit.length; i++) bin2 += String.fromCharCode(kit[i]);
            return btoa(bin2);
        }
        const tw = maxX - minX + 1;
        const th = maxY - minY + 1;
        const bearingX = minX - 4;
        const bearingY = (Math.round(px) + 6) - minY;
        const out = new Uint8Array(20 + tw * th * 4);
        const dv = new DataView(out.buffer);
        dv.setUint32(0, tw, true);
        dv.setUint32(4, th, true);
        dv.setInt32(8, bearingX, true);
        dv.setInt32(12, bearingY, true);
        dv.setUint32(16, advance, true);
        let o = 20;
        for (let y = minY; y <= maxY; y++) {
            for (let x = minX; x <= maxX; x++) {
                const si = (y * gw + x) * 4;
                out[o++] = data[si];     // r (white, keep for modulate)
                out[o++] = data[si + 1];
                out[o++] = data[si + 2];
                out[o++] = data[si + 3]; // a
            }
        }
        // Base64 encode (small glyph buffers) so JS interop marshals cleanly on all paths.
        let bin = "";
        for (let i = 0; i < out.length; i++) bin += String.fromCharCode(out[i]);
        return btoa(bin);
    }

    function startLoop() {
        if (started) return;
        started = true;
        let last = performance.now();
        let busy = false;
        function step(now) {
            if (window.SSMV_PAUSE) { rafId = requestAnimationFrame(step); return; }
            const dt = Math.min((now - last) / 1000.0, 0.1);
            last = now;
            // Wall-clock frame counter (uses real rAF timestamps, unaffected by dt clamping).
            prof.stepCount++;
            profAcc.stepCount++;
            if (profAcc.stepWall0 === 0) profAcc.stepWall0 = now;
            if (busy) profAcc.skipBusy++;
            if (window.DotNet && !busy) {
                busy = true;
                const t0 = performance.now();
                DotNet.invokeMethodAsync("SSMV.WebClient", "OnFrame", dt)
                    .catch(function (err) {
                        console.error("SSMVWebGL: OnFrame failed", err);
                    })
                    .finally(function () {
                        const d = performance.now() - t0;
                        prof.dtSum += dt;
                        prof.winMs += d;
                        if (d > prof.winMax) prof.winMax = d;
                        if (d > 16.5) prof.over++;
                        profAcc.dtSum += dt;
                        profAcc.winMs += d;
                        if (d > profAcc.winMax) profAcc.winMax = d;
                        if (d > 16.5) profAcc.over++;
                        profLogIfDue();
                        busy = false;
                        // A completed engine frame means the game is presenting: hide the load bar.
                        maybeHideAfterFirstFrame();
                    });
            }
            requestAnimationFrame(step);
        }
        rafId = requestAnimationFrame(step);
        // Self-heal guard for the (rare, intermittent) mono-wasm thread race that can wedge the
        // wasm main thread mid-game: when a game WebSocket is OPEN but the frame loop stops sending
        // anything for a while, the client can no longer be pumping — reload to recover and retry.
        clearInterval(window.__ssmvSelfHeal);
        window.__ssmvSelfHeal = setInterval(function () {
            if (wsOpen && wsLastSend > 0 && (performance.now() - wsLastSend) > 45000) {
                console.warn("SSMVWS self-heal: game WS open but no outbound for 45s; reloading");
                location.reload();
            }
        }, 15000);
    }

    function stop() {
        if (rafId !== null) {
            cancelAnimationFrame(rafId);
            rafId = null;
        }
        started = false;
    }

    function resume() {
        startLoop();
    }

    // ---- WebSocket game transport (dedicated network worker) ----
    // The game WebSocket now lives in a dedicated Worker (ssmv.network.js). This main thread keeps
    // the high-level state/status/self-heal/raw-probe logic and RELAYS connect/send/inbound to the
    // worker — so the actual WebSocket + send() run on a separate thread, off the JS main thread
    // that also runs the wasm game and the GL renderer. Outbound frames are transferred to the
    // worker zero-copy; inbound datagrams are transferred back. The wire format is unchanged.
    let netWorker = null;
    let wsUrl = null;
    let wsOpen = false;
    let wsPending = 0;    // async messages in flight (backpressure, main-thread side)
    let wsInLogs = 0;
    let wsLastSend = 0;   // for the self-heal watchdog (see startLoop)
    let wsRawOk = null;   // null = untested; true = ArrayBuffer->byte[] marshalling probed OK
    let wsIntentionalClose = false;
    let wsConnectTimer = null;
    let wsConnectResolvers = [];
    // Once a connection error is shown, later background status updates (e.g. Home.razor's
    // "connecting…") must not overwrite it. A new connection attempt clears this.
    let renderStatusError = false;
    let statusHideTimer = null;
    // After the transport connects, normal status updates are ignored and the overlay disappears;
    // it only comes back for an error (e.g. the server dropping).
    let statusSuppressed = false;

    function ensureNetWorker() {
        if (netWorker) return netWorker;
        netWorker = new Worker("ssmv.network.js");
        netWorker.onmessage = (e) => onNetWorkerMsg(e.data);
        netWorker.onerror = (e) => {
            console.error("SSMVNet: worker error", e && e.message);
            notifyDisconnected("network worker failed — reload to reconnect", false);
        };
        return netWorker;
    }

    function onNetWorkerMsg(msg) {
        if (!msg) return;
        try {
            if (msg.t === "in") {
                handleInbound(msg.d);
            } else if (msg.t === "state") {
                const wasOpen = wsOpen;
                wsOpen = !!msg.open;
                wsIntentionalClose = false;
                if (msg.open) {
                    renderStatusError = false;
                    window.SSMVWebGL.setRenderStatus("connected to " + wsUrl);
                    statusSuppressed = true;
                    const resolvers = wsConnectResolvers;
                    wsConnectResolvers = [];
                    for (const r of resolvers) r(true);
                } else if (wasOpen || msg.fail) {
                    if (msg.fail) {
                        const resolvers = wsConnectResolvers;
                        wsConnectResolvers = [];
                        for (const r of resolvers) r(false);
                        notifyDisconnected("cannot reach game server at " + wsUrl + " — is the server running?", true);
                    } else {
                        notifyDisconnected("disconnected from server" +
                            (msg.reason ? " (" + msg.reason + ")" : (msg.code ? " (code " + msg.code + ")" : "")) +
                            " — reload to reconnect", false);
                    }
                }
            }
        } catch (e) {
            console.error("SSMVNet: main message handler failed", e);
        }
    }

    // Surface connection loss in the always-visible status overlay (and to the .NET transport,
    // which flips its IsConnected state). Without this the game just silently freezes on a dead
    // socket with no indication that the server went away.
    function notifyDisconnected(message, failed) {
        window.SSMVWebGL.setRenderStatus(message, true);
        try {
            if (window.DotNet) {
                if (failed) DotNet.invokeMethodAsync("SSMV.WebClient", "OnWsConnectionFailed", message);
                else DotNet.invokeMethodAsync("SSMV.WebClient", "OnWsDisconnected", message);
            }
        } catch (e) {
            console.error("SSMVWebGL: disconnect notify failed", e);
        }
    }

    // Probe once whether passing the raw ArrayBuffer to .NET works. If it does we skip the base64
    // round-trip (~33% bloat + 2 extra copies per datagram), which matters a lot during the huge
    // game-state flood (helps keep the wasm heap off the OOM cliff).
    async function ensureWsRawOk() {
        if (wsRawOk !== null) return wsRawOk;
        try {
            const ok = await DotNet.invokeMethodAsync("SSMV.WebClient", "WsRawProbe", new Uint8Array([1, 2, 3, 4]));
            wsRawOk = !!ok;
            console.log("SSMVWS raw-marshal probe: " + wsRawOk);
        } catch (e) {
            wsRawOk = false;
        }
        return wsRawOk;
    }

    // Inbound datagram from the worker → wasm (raw-marshal probe first, base64 fallback).
    async function handleInbound(raw) {
        if (!window.DotNet) return;
        try {
            if (await ensureWsRawOk()) {
                // IMPORTANT: pass a TypedArray, NOT a raw ArrayBuffer. Blazor's JSInterop marshals
                // Uint8Array -> byte[] for [JSInvokable] params, but a bare ArrayBuffer is not
                // auto-converted and the invocation is silently dropped.
                let u8 = raw instanceof Uint8Array ? raw : new Uint8Array(raw);
                DotNet.invokeMethodAsync("SSMV.WebClient", "OnWsMessageRaw", u8);
                return;
            }
            let u = raw instanceof Uint8Array ? raw : new Uint8Array(raw);
            if (wsInLogs < 8) { wsInLogs++; console.log("SSMVWS recv " + u.length + " bytes: " + Array.prototype.map.call(u.subarray(0, 16), b => b.toString(16).padStart(2, '0')).join('')); }
            let s = "";
            for (let i = 0; i < u.length; i += 8192) s += String.fromCharCode.apply(null, u.subarray(i, i + 8192));
            DotNet.invokeMethodAsync("SSMV.WebClient", "OnWsMessage", btoa(s));
        } catch (e) {
            console.error("SSMVWebGL: ws message marshal failed", e);
        }
    }

    function wsConnect(url) {
        wsUrl = url;
        renderStatusError = false;
        statusSuppressed = false;
        wsIntentionalClose = true;
        try { ensureNetWorker().postMessage({ t: "close" }); } catch (e) { }
        wsIntentionalClose = false;
        if (wsConnectTimer) { clearTimeout(wsConnectTimer); wsConnectTimer = null; }
        return new Promise((resolve) => {
            // 15s connect timeout (BUG-002: a dead server must not hang "connecting…" forever).
            wsConnectTimer = setTimeout(() => {
                const resolvers = wsConnectResolvers;
                wsConnectResolvers = [];
                wsOpen = false;
                const msg = "cannot reach game server at " + url + " — connection timed out (is the server running?)";
                console.error("SSMVWS " + msg);
                notifyDisconnected(msg, true);
                for (const r of resolvers) r(false);
                resolve(false);
            }, 15000);
            wsConnectResolvers.push((ok) => {
                if (wsConnectTimer) { clearTimeout(wsConnectTimer); wsConnectTimer = null; }
                if (!ok) { resolve(false); return; }
                console.log("SSMVWS open " + url);
                resolve(true);
            });
            try {
                ensureNetWorker().postMessage({ t: "connect", url: url });
            } catch (e) {
                notifyDisconnected("cannot reach game server at " + url + " (" + e + ")", true);
                for (const r of wsConnectResolvers) r(false);
                wsConnectResolvers = [];
                resolve(false);
            }
        });
    }

    function wsSendBytes(bytes) {
        wsLastSend = performance.now();
        // bytes is a one-shot marshalled copy; transfer its buffer to the worker zero-copy.
        const ab = bytes.buffer instanceof ArrayBuffer ? bytes.buffer : bytes;
        try { ensureNetWorker().postMessage({ t: "send-frame", d: ab }, [ab]); return true; }
        catch (e) { console.error("SSMVWebGL: wsSend failed", e); return false; }
    }

    // Sends MULTIPLE game datagrams from ONE interop call. `data` is a length-prefixed concatenation
    // of frames ([int32 LE n][n bytes] ...); the worker splits it back into individual WebSocket
    // messages (the wire format is unchanged). Transferred to the worker zero-copy. The previous
    // per-frame wsSendBytes cost one full JSInterop dispatch + byte[] marshalling PER datagram, and
    // even after batching the send ran on the JS main thread — moving it into the worker removes the
    // main-thread send + its interop marshalling entirely.
    function wsSendBytesBatch(data) {
        wsLastSend = performance.now();
        const ab = data.buffer instanceof ArrayBuffer ? data.buffer : data;
        try { ensureNetWorker().postMessage({ t: "send-batch", d: ab }, [ab]); return true; }
        catch (e) { console.error("SSMVWebGL: wsSendBytesBatch failed", e); return false; }
    }

    // Zero-copy outbound batch: the C# transport writes the length-prefixed concatenation into its
    // pinned wasm-heap buffer; this synchronously slices the bytes out of the shared heap into a
    // fresh ArrayBuffer and transfers it to the network worker — no Blazor byte[] marshalling and no
    // main-thread copy beyond one native slice. MUST be synchronous (the render flush reuses the
    // same heap region later this frame).
    function wsSendFromHeap(addr, length) {
        wsLastSend = performance.now();
        try {
            const rt = getDotnetRuntime(0);
            const h = rt && rt.Module && rt.Module.HEAP8;
            if (!h) return false;
            const b = h.buffer;
            if (addr + length > b.byteLength) return false;
            const copy = new Uint8Array(b, addr, length).slice(); // fresh copy for the worker
            ensureNetWorker().postMessage({ t: "send-batch", d: copy.buffer }, [copy.buffer]);
            return true;
        } catch (e) {
            console.error("SSMVWebGL: wsSendFromHeap failed", e);
            return false;
        }
    }

    function wsSendB64(b64) {
        const bin = atob(b64);
        const u = new Uint8Array(bin.length);
        for (let i = 0; i < bin.length; i++) u[i] = bin.charCodeAt(i);
        wsSendBytes(u.buffer);
    }

    function wsClose() {
        wsIntentionalClose = true;
        if (wsConnectTimer) { clearTimeout(wsConnectTimer); wsConnectTimer = null; }
        if (netWorker) { try { netWorker.postMessage({ t: "close" }); } catch (e) { } }
        wsOpen = false;
        wsConnectResolvers = [];
    }

    // Outbound game-datagram pump: flush frames queued by the .NET Lidgren network thread on a
    // fast, frame-independent cadence instead of only once per rAF frame (see
    // WebSocketTransport.Pump). This timer can only fire while the JS main thread is free (it
    // cannot run inside OnFrame), so it never competes with rendering; combined with the mid-frame
    // yields in FrameDriver.OnFrame it removes the render-cadence coupling that inflated the
    // client's measured ping to ~400-750ms over a ~0ms loopback link (see BUGS.md BUG-003). No-op
    // while the WS is closed or no pump is up-to-date; Pump() itself is a no-op when the .NET
    // queue is empty, so the interop cost of this timer is negligible.
    let pumpBusy = false;
    setInterval(function () {
        if (!wsOpen || !window.DotNet || pumpBusy) return;
        pumpBusy = true;
        DotNet.invokeMethodAsync("SSMV.WebClient", "Pump")
            .catch(function (e) {})
            .then(function () { pumpBusy = false; });
    }, 8);


    // ---- boot progress overlay control ------------------------------------
    // The #boot-progress DOM (see index.html) is styled in css/app.css. The indeterminate sweep is
    // a compositor animation, so it keeps moving even while the wasm main thread is blocked in the
    // synchronous engine boot — the player sees an active loading bar instead of a black screen.
    function bootProgressEl() {
        return document.getElementById("boot-progress");
    }

    // The whole loading scene (backdrop + logo + bar) lives in #boot-scene; show/hide it as one.
    function bootSceneEl() {
        return document.getElementById("boot-scene");
    }

    function showBootScene() {
        const el = bootSceneEl();
        if (el) el.style.display = "block";
    }

    // Determinate progress: set the fill width to pct (0..100) and a label; percentage is shown.
    function setLoadProgress(pct, label) {
        const el = bootProgressEl();
        if (!el) return;
        showBootScene();
        el.classList.remove("indeterminate", "error");
        startBootDonePoller();
        const clamped = Math.max(0, Math.min(100, Number(pct) || 0));
        const fill = document.getElementById("boot-progress-fill");
        const meta = document.getElementById("boot-progress-meta");
        const lab = document.getElementById("boot-progress-label");
        if (fill) fill.style.width = clamped + "%";
        if (lab) lab.textContent = label || "";
        if (meta) meta.textContent = Math.round(clamped) + "%";
    }

    // Indeterminate mode: hides the percentage and shows an animated scanner. Use for long phases
    // whose progress we cannot measure (the per-section pushes are unavailable / boot fallback).
    function setLoadIndeterminate(label) {
        const el = bootProgressEl();
        if (!el) return;
        showBootScene();
        el.classList.remove("error");
        el.classList.add("indeterminate");
        startBootDonePoller();
        const lab = document.getElementById("boot-progress-label");
        if (lab) lab.textContent = label || "";
    }

    // Frozen on an error (e.g. boot threw): keep the bar visible in red so the failure is obvious.
    function setLoadError(label) {
        const el = bootProgressEl();
        if (!el) return;
        showBootScene();
        el.classList.add("error");
        el.classList.remove("indeterminate");
        const lab = document.getElementById("boot-progress-label");
        if (lab) lab.textContent = label || "Load failed";
    }

    // Hide the whole loading scene (backdrop + logo + bar) once the game has taken over.
    function finishLoad() {
        const scene = bootSceneEl();
        if (scene) scene.style.display = "none";
        const el = bootProgressEl();
        if (el) el.classList.remove("indeterminate", "error");
    }

    // ---- boot-completion handoff ------------------------------------------
    // After the long synchronous engine boot, C#rarr;JS interop completions are unreliable on this
    // threaded wasm runtime, so the C# boot driver deliberately does NOT start the game loop or
    // hide the bar. Instead the (always-free) JS side polls a trivial C# static until the boot is
    // done, then starts the loop itself and only hides the bar once the game has actually presented
    // its first frame. This removes every fragile C# continuation from the boot's critical path.
    let bootDonePollTimer = null;
    let bootDoneSeen = false;
    let bootBarHidden = false;

    function startBootDonePoller() {
        if (bootDonePollTimer || bootDoneSeen) return;
        bootDonePollTimer = setInterval(function () {
            if (typeof window.DotNet === "undefined") return;
            DotNet.invokeMethodAsync("SSMV.WebClient", "IsBootComplete")
                .then(function (ok) {
                    if (ok) {
                        clearInterval(bootDonePollTimer);
                        bootDonePollTimer = null;
                        onBootComplete();
                    }
                })
                .catch(function () { /* the assembly may not be loaded yet; keep polling */ });
        }, 250);
    }

    function onBootComplete() {
        bootDoneSeen = true;
        bootBarHidden = false;
        // Keep a visible (moving) indicator while the game's first frames are prepared.
        setLoadIndeterminate("Starting game…");
        // Start the engine loop from JS. startLoop() guards against being called twice.
        startLoop();

        // If prototype baking was requested, fetch the captured (pre-parsed) prototype documents and
        // stash them so the build tooling can ship them as a baked pack / the cache can reuse them.
        if (bakedCaptureRequested) {
            getBakedCaptureB64().then(function (b64) {
                if (b64) window.__ssmvBakedCaptureB64 = b64;
            }).catch(function () {});
        }
    }

    // Called after each OnFrame completes; the first completed frame means the game is presentable.
    function maybeHideAfterFirstFrame() {
        if (bootDoneSeen && !bootBarHidden) {
            bootBarHidden = true;
            finishLoad();
        }
    }

    // ---- Web prototype baking (produce the baked pack / cache) --------------
    // Producing is done purely from JS: enable capture before the boot, and the boot-complete
    // handoff below fetches the captured bytes (JSrarr;C# is reliable; Crarr;JS after the long boot is not).
    let bakedCaptureRequested = false;
    let bakedCaptureRequestedSent = false;

    function enableBakedCapture() {
        bakedCaptureRequested = true;
        if (window.DotNet && !bakedCaptureRequestedSent) {
            bakedCaptureRequestedSent = true;
            DotNet.invokeMethodAsync("SSMV.WebClient", "EnableBakedCapture").catch(function () {});
        }
    }

    async function getBakedCaptureB64() {
        if (!window.DotNet) return null;
        try {
            const bytes = await DotNet.invokeMethodAsync("SSMV.WebClient", "GetBakedCapture");
            if (!bytes || !bytes.length) return null;
            let bin = "";
            for (let i = 0; i < bytes.length; i++) bin += String.fromCharCode(bytes[i]);
            return btoa(bin);
        } catch (e) {
            return null;
        }
    }

    window.SSMVWebGL = {
        init: init,
        getScreenSize: function () { return [canvas ? canvas.width : 1280, canvas ? canvas.height : 720]; },
        exec: execBinary,
        execBinary: execBinary,
        execMemory: execMemory,
        readHeap: readHeap,
        findSentinel: findSentinel,
        startLoop: startLoop,
        stop: stop,
        resume: resume,
        fetchBytes: fetchBytes,
        fetchBytesProgress: fetchBytesProgress,
        startBootDonePoller: startBootDonePoller,
        enableBakedCapture: enableBakedCapture,
        getBakedCaptureB64: getBakedCaptureB64,
        // Boot progress overlay control (see index.html + app.css).
        setLoadProgress: setLoadProgress,
        setLoadIndeterminate: setLoadIndeterminate,
        setLoadError: setLoadError,
        finishLoad: finishLoad,
        createTexture: createTexture,
        updateTexture: updateTexture,
        deleteTexture: deleteTexture,
        registerFont: registerFont,
        rasterGlyph: rasterGlyph,
        wsConnect: wsConnect,
        wsSendB64: wsSendB64,
        wsSendBytes: wsSendBytes,
        wsSendBytesBatch: wsSendBytesBatch,
        wsSendFromHeap: wsSendFromHeap,
        wsClose: wsClose,
        lightingSupported: lightingSupported,
        // Diagnostic: per-frame batching/draw statistics (last finished batch of the stream).
        getFrameStats: function () {
            return statLastFrames;
        },
        // Real GPU texture footprint: number of textures and total RGBA bytes (w*h*4).
        getTextureStats: function () {
            let count = 0, bytes = 0;
            const big = [];
            for (const id in textures) {
                const t = textures[id];
                if (!t) continue;
                const b = t.w * t.h * 4;
                count++; bytes += b;
                big.push([b, t.w + "x" + t.h]);
            }
            big.sort((a, b) => b[0] - a[0]);
            return { count: count, mb: Math.round(bytes / 1048576 * 100) / 100, top: big.slice(0, 10).map(x => x[1] + "=" + Math.round(x[0] / 1024) + "KB") };
        },
        // Self-contained shadow test: renders a synthetic light + occluder into the light FBO and reads
        // back the lightmap on the lit side vs the shadowed side of the occluder. Returns sampled red
        // values (0-255) so the shadow path can be verified without the game world.
        selfTestShadows: function () {
            if (!gl) return "no-gl";
            if (!ensureLightResources()) return "no-light-fbo";
            const prevAmb = pendingAmbient, prevL = pendingLights, prevO = pendingOccluders, prevLit = litActive;

            // Light at NDC (-0.6, 0); vertical occluder bar at x in [-0.05,0.05]; ambient black.
            pendingAmbient = [0, 0, 0];
            pendingOccluders = [{ v: [[-0.05, -0.3], [0.05, -0.3], [0.05, 0.3], [-0.05, 0.3]], mask: 0 }];
            pendingLights = [{ nx: -0.6, ny: 0, rad: 800, range: 100, r: 1, g: 1, b: 1, falloff: 1.0, curve: 0, castShadows: true }];
            litActive = false;
            runLightPass();

            const fb = lightFbo;
            gl.bindFramebuffer(gl.FRAMEBUFFER, fb);
            const rd = (nx, ny) => {
                const px = Math.max(0, Math.min(canvas.width - 1, Math.round((nx + 1) / 2 * canvas.width)));
                const py = Math.max(0, Math.min(canvas.height - 1, Math.round((ny + 1) / 2 * canvas.height)));
                const o = new Uint8Array(4);
                gl.readPixels(px, py, 1, 1, gl.RGBA, gl.UNSIGNED_BYTE, o);
                return o[0];
            };
            // lit side: between light and bar; shadow side: just right of the bar (behind it from the light).
            const lit = rd(-0.3, 0);
            const shadow = rd(0.3, 0);
            const shadow2 = rd(0.15, 0.05);
            const farNoShadow = rd(-0.9, 0.0); // left of light (lit side, no occluder)
            gl.bindFramebuffer(gl.FRAMEBUFFER, null);

            pendingAmbient = prevAmb; pendingLights = prevL; pendingOccluders = prevO; litActive = prevLit;
            return JSON.stringify({ lit: lit, shadow: shadow, shadow2: shadow2, litFar: farNoShadow,
                verdict: (lit > 100 && shadow < 30) ? "SHADOWS_OK" : "SHADOWS_BROKEN" });
        },
        isRunning: function () { return started; },
        // Status text for the fixed overlay. Replaces the old eval()-of-interpolated-string
        // approach (which broke with a SyntaxError when text contained a quote, backslash or
        // newline). text is marshalled by Blazor, so this is injection-safe.
        setRenderStatus: function (text, isError) {
            const el = document.getElementById('render-status');
            if (!el) return;
            if (isError) {
                renderStatusError = true;
                statusSuppressed = false;
            } else {
                if (renderStatusError || statusSuppressed)
                    return; // keep an error visible / don't re-show after a successful connect
            }

            el.style.display = 'block';
            el.textContent = (isError ? 'ERROR: ' : 'render status: ') + text;
            el.style.color = isError ? '#ffb0b0' : '#9fdcff';
            el.style.background = isError ? 'rgba(70,0,0,0.88)' : 'rgba(0,0,0,0.65)';
            el.style.whiteSpace = isError ? 'normal' : 'nowrap';

            if (statusHideTimer) {
                clearTimeout(statusHideTimer);
                statusHideTimer = null;
            }
            if (!isError) {
                // Hide a transient boot/progress message even if the caller never sends another.
                statusHideTimer = setTimeout(function () { el.style.display = 'none'; }, 5000);
            }
        },
        clearRenderStatusError: function () {
            renderStatusError = false;
        },
        textInputStart: function () {
            try { focusText(); } catch (e) { console.error("SSMVWebGL textInputStart failed", e); }
        },
        textInputStop: function () {
            try { blurText(); } catch (e) { console.error("SSMVWebGL textInputStop failed", e); }
        },
        // Diagnostic: read back a region of a texture by id and return its mean RGBA (0-255).
        // Used to verify what pixels are actually in GPU memory (e.g. the pizza RSI sheet).
        readbackTexture: function (id, x, y, w, h) {
            try {
                const t = textures[id];
                if (!t || !gl) return "no-texture-" + id;
                const fb = gl.createFramebuffer();
                gl.bindFramebuffer(gl.FRAMEBUFFER, fb);
                gl.framebufferTexture2D(gl.FRAMEBUFFER, gl.COLOR_ATTACHMENT0, gl.TEXTURE_2D, t.tex, 0);
                const W = t.w, H = t.h;
                const x0 = Math.max(0, Math.floor(x)), y0 = Math.max(0, Math.floor(y));
                const w2 = Math.max(1, Math.min(W - x0, Math.floor(w)));
                const h2 = Math.max(1, Math.min(H - y0, Math.floor(h)));
                const buf = new Uint8Array(w2 * h2 * 4);
                gl.readPixels(x0, y0, w2, h2, gl.RGBA, gl.UNSIGNED_BYTE, buf);
                gl.bindFramebuffer(gl.FRAMEBUFFER, null);
                gl.deleteFramebuffer(fb);
                // NOTE: readPixels reads GL rows (v increases downward). Rows here: buf row i = GL v (i+0.5)/h2.
                let r=0,g=0,b=0,a=0,n=0;
                for (let i=0;i<buf.length;i+=4){ if(buf[i+3]>40){ r+=buf[i]; g+=buf[i+1]; b+=buf[i+2]; a+=buf[i+3]; n++; } }
                if (n===0) return "transparent";
                return "mean=" + (r/n|0) + "," + (g/n|0) + "," + (b/n|0) + " alphaMean=" + (a/n|0) + " size=" + w2 + "x" + h2;
            } catch (e) {
                return "readback-err " + e;
            }
        },
        // Diagnostic: dump an entire texture as a base64 PNG data-URL (to compare GPU atlas
        // contents against the source). Returns "" on error.
        dumpTexture: function (id) {
            try {
                const t = textures[id];
                if (!t || !gl) return "";
                const W = t.w, H = t.h;
                const fb = gl.createFramebuffer();
                gl.bindFramebuffer(gl.FRAMEBUFFER, fb);
                gl.framebufferTexture2D(gl.FRAMEBUFFER, gl.COLOR_ATTACHMENT0, gl.TEXTURE_2D, t.tex, 0);
                const buf = new Uint8Array(W * H * 4);
                gl.readPixels(0, 0, W, H, gl.RGBA, gl.UNSIGNED_BYTE, buf);
                gl.bindFramebuffer(gl.FRAMEBUFFER, null);
                gl.deleteFramebuffer(fb);
                // readPixels is GL-space (row 0 = v=0 = bottom of texture). The texture was uploaded
                // with UNPACK_FLIP_Y so image-top is at v=1. To reconstruct the IMAGE (top-down),
                // reverse the rows.
                const cv = document.createElement("canvas");
                cv.width = W; cv.height = H;
                const ctx = cv.getContext("2d");
                const img = ctx.createImageData(W, H);
                const rowBytes = W * 4;
                for (let y = 0; y < H; y++) {
                    const srcRow = H - 1 - y;            // top-down output row
                    const dst = y * rowBytes;
                    const src = srcRow * rowBytes;
                    img.data.set(buf.subarray(src, src + rowBytes), dst);
                }
                ctx.putImageData(img, 0, 0);
                return cv.toDataURL("image/png");
            } catch (e) {
                return "DUMPERR:" + e;
            }
        },
        // Diagnostic: find textures (of a given width) whose region (x,y,w,h in GL space) has a
        // mean RGB below maxRGB and alphaMean above minAlpha. Returns "id:readback | ...".
        findByRegionMean: function (w, x, y, w2, h2, maxRGB, minAlpha) {
            const ids = SSMVWebGL.listTexturesOfSize(w).split(",").filter(s => s);
            const out = [];
            for (const id of ids) {
                const rb = SSMVWebGL.readbackTexture(+id, x, y, w2, h2);
                const m = /^mean=(\d+),(\d+),(\d+) alphaMean=(\d+)/.exec(rb || "");
                if (m && +m[1] < maxRGB && +m[2] < maxRGB && +m[3] < maxRGB && +m[4] >= minAlpha) {
                    out.push(id + ":" + rb);
                }
            }
            return out.join(" | ") || "none";
        },
        // List textures of a given width (and tag IDs), so the pizza sheet (416x416) can be probed.
        listTexturesOfSize: function (w) {
            const out = [];
            for (const id in textures) {
                if (textures[id].w === w) out.push(id);
            }
            return out.sort((a,b)=>a-b).join(",");
        },
    };
})();
