using System.Collections.Generic;
using UnityEngine;

internal static class GameplayHudArt
{
    private static readonly Dictionary<string, Texture2D> Icons = new Dictionary<string, Texture2D>();
    internal static Color SpeakerColor(object scene, object writer)
    {
        object portrait = GameAccess.Get<object>(scene, "profileBox");
        if (!GameAccess.Get<bool>(writer, "isPortrait") || !GameAccess.Get<bool>(portrait, "ProfileVisible"))
            return Color.white;
        string speaker = GameAccess.Get<string>(portrait, "target");
        if (string.IsNullOrWhiteSpace(speaker))
            return Color.white;
        uint hash = 2166136261u;
        foreach (char c in speaker)
            hash = unchecked((hash ^ char.ToUpperInvariant(c)) * 16777619u);
        return Color.HSVToRGB((hash % 360u) / 360f, .31f, 1f);
    }

    internal static Rect Viewport(Camera camera)
    {
        Rect view = camera.pixelRect;
        Rect safe = Screen.safeArea;
        float left = Mathf.Max(view.xMin, safe.xMin);
        float right = Mathf.Min(view.xMax, safe.xMax);
        float top = Screen.height - Mathf.Min(view.yMax, safe.yMax);
        float bottom = Screen.height - Mathf.Max(view.yMin, safe.yMin);
        return Rect.MinMaxRect(left, top, right, bottom);
    }

    internal static bool TryBounds(Camera camera, Component component, out Rect area)
    {
        area = new Rect();
        if (component == null || !component.gameObject.activeInHierarchy)
            return false;
        var renderer = component.GetComponent<Renderer>();
        if (renderer == null || !renderer.enabled)
            return false;
        return TryBounds(camera, renderer.bounds, out area);
    }

    internal static bool TryBounds(Camera camera, Bounds bounds, out Rect area)
    {
        area = new Rect();
        Vector3 a = camera.WorldToScreenPoint(bounds.min);
        Vector3 b = camera.WorldToScreenPoint(bounds.max);
        if (a.z <= 0 || b.z <= 0)
            return false;
        area = Rect.MinMaxRect(Mathf.Min(a.x, b.x), Screen.height - Mathf.Max(a.y, b.y),
            Mathf.Max(a.x, b.x), Screen.height - Mathf.Min(a.y, b.y));
        return area.width > 1 && area.height > 1 && Viewport(camera).Overlaps(area);
    }

    internal static void Marker(Vector2 center, float size, bool pulse, GameplayProgress.ActionStatus status)
    {
        Color amber = new Color(1f, .81f, .26f);
        Color cyan = new Color(.25f, 1f, .96f);
        Color ink = new Color(.025f, .018f, .045f);
        float phase = .5f - .5f * Mathf.Cos(Time.unscaledTime * (2f * Mathf.PI / 1.6f));
        bool followUp = status == GameplayProgress.ActionStatus.FollowUp;
        var violet = new Color(.85f, .65f, 1f);
        Color accent = followUp ? Color.Lerp(violet, Color.white, phase) : pulse ? Color.Lerp(cyan, amber, phase) : cyan;
        float edge = Mathf.Max(2f, Mathf.Round(size * .11f));
        Rect box = new Rect(center.x - size / 2f, center.y - size / 2f, size, size);
        Color saved = GUI.color;
        try
        {
            GUI.color = ink;
            GUI.DrawTexture(new Rect(box.x - edge, box.y - edge, size + edge * 2f, size + edge * 2f), Texture2D.whiteTexture);
            GUI.color = accent;
            GUI.DrawTexture(box, Texture2D.whiteTexture);
            var face = new Rect(box.x + edge, box.y + edge, size - edge * 2f, size - edge * 2f);
            Draw(followUp ? "followup" : status == GameplayProgress.ActionStatus.Covered ? "check" : "target", face, accent, ink);
        }
        finally { GUI.color = saved; }
    }

    internal static void Action(string verb, Rect box, GameplayProgress.ActionStatus? status)
    {
        var ink = new Color(.035f, .026f, .074f);
        var pale = new Color(.83f, .93f, 1f);
        Color accent = pale;
        string state = "pending";
        switch (status)
        {
            case GameplayProgress.ActionStatus.Tried:
                accent = new Color(1f, .78f, .21f);
                state = "replay";
                break;
            case GameplayProgress.ActionStatus.Covered:
                accent = new Color(.52f, 1f, .73f);
                state = "check";
                break;
            case GameplayProgress.ActionStatus.FollowUp:
                accent = new Color(.85f, .65f, 1f);
                state = "followup";
                break;
        }
        float edge = Mathf.Max(2f, Mathf.Round(box.height * .045f));
        Color saved = GUI.color;
        try
        {
            GUI.color = ink;
            GUI.DrawTexture(box, Texture2D.whiteTexture);
            GUI.color = accent;
            var frame = new Rect(box.x + edge, box.y + edge, box.width - edge * 2f, box.height - edge * 2f);
            GUI.DrawTexture(frame, Texture2D.whiteTexture);
            var face = new Rect(frame.x + edge, frame.y + edge, frame.width - edge * 2f, frame.height - edge * 2f);
            GUI.color = ink;
            GUI.DrawTexture(face, Texture2D.whiteTexture);
            float verbSize = box.height * .98f;
            float verbX = status.HasValue ? box.x + edge : box.center.x - verbSize * .5f;
            GUI.color = accent;
            GUI.DrawTexture(new Rect(verbX, box.y, verbSize, verbSize), Texture(verb));
            if (!status.HasValue)
                return;
            float railX = box.x + box.height * .96f;
            var rail = new Rect(railX, face.y, face.xMax - railX, face.height);
            GUI.DrawTexture(rail, Texture2D.whiteTexture);
            GUI.color = ink;
            float badge = rail.width * .95f;
            GUI.DrawTexture(new Rect(rail.center.x - badge * .5f, rail.center.y - badge * .5f, badge, badge), Texture(state));
        }
        finally { GUI.color = saved; }
    }

    internal static void Check(Rect box)
    {
        Draw("check", box, new Color(.64f, 1f, .72f), new Color(.055f, .035f, .1f, .98f));
    }

    private static void Draw(string key, Rect box, Color foreground, Color background)
    {
        Color saved = GUI.color;
        try
        {
            GUI.color = background;
            GUI.DrawTexture(box, Texture2D.whiteTexture);
            GUI.color = foreground;
            GUI.DrawTexture(box, Texture(key));
        }
        finally { GUI.color = saved; }
    }

    private static Texture2D Texture(string key)
    {
        if (key != "look" && key != "talk" && key != "use" && key != "item" &&
            key != "scroll" && key != "target" && key != "check" && key != "replay" && key != "pending" && key != "followup")
            key = "use";
        Texture2D texture;
        if (Icons.TryGetValue(key, out texture) && texture != null)
            return texture;
        string[] glyph;
        switch (key)
        {
            case "look":
                glyph = new[] { "..###..", ".#...#.", "#..#..#", "#.###.#", "#..#..#", ".#...#.", "..###.." };
                break;
            case "talk":
                glyph = new[] { ".#####.", "#.....#", "#.#.#.#", "#.....#", ".#####.", "..#....", ".#....." };
                break;
            case "item":
                glyph = new[] { "..###..", ".#...#.", "#######", "#.....#", "#.###.#", "#.....#", "#######" };
                break;
            case "scroll":
                glyph = new[] { ".#####.", ".#...#.", ".###.#.", ".#...#.", ".###.#.", ".#...#.", ".#####." };
                break;
            case "target":
                glyph = new[] { "##...##", "#.....#", ".......", "...#...", ".......", "#.....#", "##...##" };
                break;
            case "check":
                glyph = new[] { ".......", ".....#.", "....##.", "#..##..", "####...", ".##....", "......." };
                break;
            case "replay":
                glyph = new[] { "..####.", ".##...#", "###...#", "......#", "#.....#", ".#####.", "......." };
                break;
            case "pending":
                glyph = new[] { "...#...", "..#.#..", ".#...#.", "#.....#", ".#...#.", "..#.#..", "...#..." };
                break;
            case "followup":
                glyph = new[] { "..###..", "..###..", "...#...", "...#...", ".......", "..###..", "..###.." };
                break;
            default:
                glyph = new[] { "..##...", "..##...", "..####.", "#.###.#", "##....#", ".#...#.", "..###.." };
                break;
        }
        texture = new Texture2D(9, 9, TextureFormat.RGBA32, false);
        texture.filterMode = FilterMode.Point;
        texture.wrapMode = TextureWrapMode.Clamp;
        texture.hideFlags = HideFlags.HideAndDontSave;
        var pixels = new Color32[81];
        for (int y = 0; y < glyph.Length; ++y)
            for (int x = 0; x < glyph[y].Length; ++x)
                if (glyph[y][x] == '#')
                    pixels[(7 - y) * 9 + x + 1] = new Color32(255, 255, 255, 255);
        texture.SetPixels32(pixels);
        texture.Apply(false, true);
        Icons[key] = texture;
        return texture;
    }
}
