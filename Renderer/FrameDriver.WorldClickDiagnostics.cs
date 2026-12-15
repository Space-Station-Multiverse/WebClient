using System.Numerics;
using System.Text.Json;
using Content.Client.Clickable;
using Content.Client.Gameplay;
using Content.Shared.Hands.EntitySystems;
using Microsoft.JSInterop;
using Robust.Client.ComponentTrees;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Client.Player;
using Robust.Client.State;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.CustomControls;
using Robust.Shared.GameObjects;
using Robust.Shared.Physics;
using Robust.Shared.IoC;
using Robust.Shared.Map;
using Robust.Shared.Maths;

namespace SSMV.WebClient.Renderer;

public static partial class FrameDriver
{
    private static IViewportControl? _worldClickSavedViewport;

    // Compare the exact world query with queries using independently transformed scalar bounds.
    // This deliberately does not pick test points using the click map being tested.
    [JSInvokable]
    public static string CompareWorldClickQueries(double x, double y, int targetId)
    {
        var em = IoCManager.Resolve<IEntityManager>();
        var transforms = em.System<SharedTransformSystem>();
        var sprites = em.System<SpriteTreeSystem>();
        var ui = IoCManager.Resolve<IUserInterfaceManagerInternal>();
        var screen = new ScreenCoordinates(new Vector2((float) x, (float) y), new WindowId(1));
        if (ui.MouseGetControl(screen) is not IViewportControl viewport)
            return "not-viewport";

        var map = viewport.ScreenToMap(screen.Position);
        var target = new EntityUid(targetId);
        var worldBounds = Box2.CenteredAround(map.Position, Vector2.One);
        var trees = new List<object>();
        foreach (var (treeId, tree) in sprites.GetIntersectingTrees(map.MapId, worldBounds))
        {
            var matrix = transforms.GetInvWorldMatrix(treeId);
            var optimized = matrix.TransformBox(new Box2Rotated(worldBounds));
            var scalar = ScalarTransformBox(matrix, worldBounds);
            var optimizedHits = tree.Tree.QueryAabb(optimized, true).Select(e => e.Uid.Id).ToArray();
            var scalarHits = tree.Tree.QueryAabb(scalar, true).Select(e => e.Uid.Id).ToArray();
            var directSet = new HashSet<ComponentTreeEntry<SpriteComponent>>();
            tree.Tree.QueryAabb(ref directSet, static (ref HashSet<ComponentTreeEntry<SpriteComponent>> state,
                in ComponentTreeEntry<SpriteComponent> value) => { state.Add(value); return true; }, optimized, true);
            trees.Add(new
            {
                tree = treeId.Id,
                matrix = new[] { matrix.M11, matrix.M12, matrix.M21, matrix.M22, matrix.M31, matrix.M32 },
                optimized = BoxValues(optimized), scalar = BoxValues(scalar),
                optimizedHits, scalarHits, hashSetHits = directSet.Select(e => e.Uid.Id).ToArray(),
            });
        }

        var candidates = sprites.QueryAabb(map.MapId, worldBounds).Select(e => e.Uid.Id).ToArray();
        var list = new List<Entity<SpriteComponent, TransformComponent>>();
        sprites.QueryAabb(list, map.MapId, worldBounds);
        var eye = IoCManager.Resolve<IEyeManager>().CurrentEye!;
        var sprite = em.GetComponent<SpriteComponent>(target);
        var accepted = em.System<ClickableSystem>().CheckClick((target, null, sprite, null),
            map.Position, eye, true, out _, out _, out _);
        var selected = (IoCManager.Resolve<IStateManager>().CurrentState as GameplayStateBase)?.GetClickedEntity(map);
        return JsonSerializer.Serialize(new
        {
            screen = new[] { x, y }, map = new[] { map.Position.X, map.Position.Y },
            worldBounds = BoxValues(worldBounds), candidates, listHits = list.Select(e => e.Owner.Id).ToArray(),
            accepted, selected = selected?.Id, trees,
        });
    }

    [JSInvokable]
    public static string GetWorldClickHands()
    {
        var em = IoCManager.Resolve<IEntityManager>();
        if (IoCManager.Resolve<IPlayerManager>().LocalPlayer?.ControlledEntity is not { } player)
            return "no-player";
        var hands = em.System<SharedHandsSystem>();
        return JsonSerializer.Serialize(new
        {
            player = player.Id,
            active = hands.GetActiveItem((player, null))?.Id,
            held = hands.EnumerateHeld((player, null)).Select(e => e.Id).ToArray(),
        });
    }

    [JSInvokable]
    public static string GetWorldClickRenderData(int targetId)
    {
        if (Robust.Client.Graphics.Clyde.ClydeWebGL.WorldClickProbeEntity != targetId)
        {
            Robust.Client.Graphics.Clyde.ClydeWebGL.WorldClickProbeEntity = targetId;
            Robust.Client.Graphics.Clyde.ClydeWebGL.WorldClickProbeQuad = null;
        }
        var em = IoCManager.Resolve<IEntityManager>();
        var target = new EntityUid(targetId);
        var sprite = em.GetComponent<SpriteComponent>(target);
        var layer = sprite.AllLayers.OfType<SpriteComponent.Layer>().First();
        var clyde = Robust.Client.Graphics.Clyde.ClydeWebGL.Current!;
        var projection = clyde.DiagWorldToPixel;
        var ui = IoCManager.Resolve<IUserInterfaceManagerInternal>();
        var viewport = (IViewportControl) ui.MouseGetControl(new ScreenCoordinates(
            new Vector2(clyde.ScreenSize.X / 2f, clyde.ScreenSize.Y / 2f), new WindowId(1)))!;
        var input = viewport.GetWorldToScreenMatrix();
        return JsonSerializer.Serialize(new
        {
            target = targetId,
            state = layer.State.ToString(),
            size = new[] { clyde.ScreenSize.X, clyde.ScreenSize.Y },
            quad = Robust.Client.Graphics.Clyde.ClydeWebGL.WorldClickProbeQuad,
            projection = new[] { projection.M11, projection.M12, projection.M21, projection.M22, projection.M31, projection.M32 },
            input = new[] { input.M11, input.M12, input.M21, input.M22, input.M31, input.M32 },
        });
    }

    [JSInvokable]
    public static void SetWorldClickLegacyProjection(bool enabled)
    {
        Robust.Client.Graphics.Clyde.ClydeWebGL.WorldClickLegacyProjection = enabled;
    }

    [JSInvokable]
    public static void SetWorldClickRootViewport(bool enabled)
    {
        var eyes = IoCManager.Resolve<IEyeManager>();
        if (enabled)
        {
            _worldClickSavedViewport ??= eyes.MainViewport;
            // Reproduce GameplayState.Startup assigning the root viewport before the HUD reloads.
            eyes.MainViewport = IoCManager.Resolve<IUserInterfaceManager>().MainViewport;
        }
        else if (_worldClickSavedViewport != null)
        {
            eyes.MainViewport = _worldClickSavedViewport;
            _worldClickSavedViewport = null;
        }
    }

    [JSInvokable]
    public static void StopWorldClickProbe()
    {
        SetWorldClickLegacyProjection(false);
        SetWorldClickRootViewport(false);
        Robust.Client.Graphics.Clyde.ClydeWebGL.WorldClickProbeEntity = -1;
        Robust.Client.Graphics.Clyde.ClydeWebGL.WorldClickProbeQuad = null;
    }

    [JSInvokable]
    public static int[] ScanWorldClickPoints(double[] points)
    {
        var ui = IoCManager.Resolve<IUserInterfaceManagerInternal>();
        var gameplay = (GameplayStateBase) IoCManager.Resolve<IStateManager>().CurrentState;
        var result = new int[points.Length / 2];
        for (var i = 0; i < result.Length; i++)
        {
            var screen = new ScreenCoordinates(new Vector2((float) points[i * 2], (float) points[i * 2 + 1]), new WindowId(1));
            result[i] = ui.MouseGetControl(screen) is IViewportControl viewport
                ? gameplay.GetClickedEntity(viewport.ScreenToMap(screen.Position))?.Id ?? -1
                : -2;
        }
        return result;
    }

    [JSInvokable]
    public static string WorldClickMathSelfTest()
    {
        var random = new Random(7421);
        var failures = new List<object>();
        const int count = 2000;
        for (var i = 0; i < count; i++)
        {
            float Next() => (float) (random.NextDouble() * 40 - 20);
            var box = Box2.FromDimensions(Next(), Next(), 1, 1);
            var matrix = i % 2 == 0 ? Matrix3x2.Identity :
                Matrix3x2.CreateRotation(Next()) * Matrix3x2.CreateTranslation(Next(), Next());
            var scalar = ScalarTransformBox(matrix, box);
            var result = matrix.TransformBox(new Box2Rotated(box));
            if (BoxValues(scalar).Zip(BoxValues(result)).Any(v => MathF.Abs(v.First - v.Second) > 0.0001f) && failures.Count < 10)
                failures.Add(new { input = BoxValues(box), expected = BoxValues(scalar), actual = BoxValues(result) });
        }
        return JsonSerializer.Serialize(new { count, failures });
    }

    private static float[] BoxValues(Box2 box) => [box.Left, box.Bottom, box.Right, box.Top];

    private static Box2 ScalarTransformBox(Matrix3x2 matrix, Box2 box)
    {
        var a = Vector2.Transform(box.BottomLeft, matrix);
        var b = Vector2.Transform(box.BottomRight, matrix);
        var c = Vector2.Transform(box.TopLeft, matrix);
        var d = Vector2.Transform(box.TopRight, matrix);
        return new Box2(Vector2.Min(Vector2.Min(a, b), Vector2.Min(c, d)),
            Vector2.Max(Vector2.Max(a, b), Vector2.Max(c, d)));
    }
}
