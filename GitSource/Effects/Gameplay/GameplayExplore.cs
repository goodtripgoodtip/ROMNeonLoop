using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;

public static class GameplayExplore
{
    private static readonly HashSet<string> Visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private static string inventoryId;
    private static object inventory;
    private static bool inventoryVisible;
    private static bool visitedLoaded;
    private static float nextGoal;
    private static MethodInfo toBool;
    private static readonly Dictionary<string, bool?> Flags = new Dictionary<string, bool?>(StringComparer.Ordinal);
    private static int flagFrame = -1;
    internal static string Objective { get; private set; }

    internal static IEnumerable Items(object menu)
    {
        return GameAccess.Get<IEnumerable>(menu, "menuItems") ?? new object[0];
    }

    internal static GameObject ItemObject(object item)
    {
        return GameAccess.Get<GameObject>(item, "item");
    }

    internal static Component Tag(GameObject target)
    {
        return target == null ? null : target.GetComponent("SetTag");
    }

    internal static void GetActions(object menu, Component tag, List<string> actions)
    {
        actions.Clear();
        var scripts = GameAccess.Get<IDictionary>(tag, "ActionList");
        if (scripts == null)
            return;
        if (!GameAccess.Get<bool>(menu, "useInteractionMenu"))
        {
            string direct = GameAccess.Get<string>(menu, "currentTag");
            if (!string.IsNullOrEmpty(direct) && scripts.Contains(direct))
                actions.Add(direct);
            return;
        }
        if (scripts.Contains("scroll"))
        {
            actions.Add("scroll");
            return;
        }
        var verbs = GameAccess.Get<string[]>(menu, "interactions");
        if (verbs == null)
            return;
        foreach (string verb in verbs)
        {
            if (string.IsNullOrEmpty(verb))
                continue;
            if (verb != "item" && scripts.Contains(verb))
                actions.Add(verb);
            else if (verb == "item")
                foreach (string key in scripts.Keys)
                    if (ItemActionAvailable(key))
                    {
                        actions.Add(verb);
                        break;
                    }
        }
    }

    internal static bool ItemActionAvailable(string action)
    {
        return action == "item" || HasInventoryAction(action);
    }

    private static bool HasInventoryAction(string action)
    {
        return Equals(GameAccess.Call(GameAccess.Type("InventoryMenu"), "HasInventoryForAction", action), true);
    }

    public static void SelectClickedItem(object menu, GameObject target)
    {
        if (!GameplayHooks.Enabled(GameplayHooks.Option.SingleClick))
            return;
        try
        {
            if (target == null || !target.activeInHierarchy || OverlayInput.IsMenuOpen() ||
                !GameAccess.Playing(GameAccess.Scene) || !GameAccess.Get<bool>(menu, "Enabled") ||
                !GameAccess.Get<bool>(menu, "takeInput"))
                return;
            object current = GameAccess.Get<object>(menu, "selected");
            var previous = ItemObject(current);
            if (previous == target || previous != null && previous.transform.position.z < target.transform.position.z &&
                Equals(GameAccess.Call(previous.GetComponent("CursorCollider"), "HasMouseOver"), true))
                return;
            foreach (object item in Items(menu))
            {
                if (ItemObject(item) != target)
                    continue;
                GameAccess.Call(menu, "set_Selected", item);
                GameAccess.Call(menu, "HighlightSelection", true);
                return;
            }
        }
        catch (Exception ex) { GameplayHud.Report(ex); }
    }

    internal static string Identity(Component tag)
    {
        var root = GameAccess.Get<GameObject>(GameAccess.Scene, "_setRoot");
        string identity = tag.name + "#" + tag.transform.GetSiblingIndex();
        for (Transform parent = tag.transform.parent; parent != null && (root == null || parent != root.transform);
            parent = parent.parent)
            identity = parent.name + "#" + parent.GetSiblingIndex() + "/" + identity;
        return (root != null ? root.name : "") + "/" + identity;
    }

    internal static bool IsApartmentWriter(Component tag)
    {
        if (!string.Equals(tag.name, "lappy", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(tag.name, "Sunset_lappy", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(tag.name, "obj_Sunset_lappy", StringComparison.OrdinalIgnoreCase))
            return false;
        var root = GameAccess.Get<GameObject>(GameAccess.Scene, "_setRoot");
        string set = Convert.ToString(GameAccess.Call(GameAccess.Type("Memory"), "Get", "currentSet", ""));
        return string.Equals(set, "SunsetApartment", StringComparison.OrdinalIgnoreCase) ||
            root != null && string.Equals(root.name, "SunsetApartment", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool? StoryFlag(string key)
    {
        if (flagFrame != Time.frameCount)
        {
            Flags.Clear();
            flagFrame = Time.frameCount;
        }
        bool? result;
        if (Flags.TryGetValue(key, out result))
            return result;
        var value = GameAccess.Call(GameAccess.Type("Memory"), "Get", key, false);
        if (value is bool)
            result = (bool)value;
        else if (value != null)
        {
            if (toBool == null)
                foreach (MethodInfo method in value.GetType().GetMethods(BindingFlags.Public | BindingFlags.Static))
                    if (method.Name == "op_Implicit" && method.ReturnType == typeof(bool))
                    {
                        toBool = method;
                        break;
                    }
            if (toBool != null && toBool.DeclaringType.IsInstanceOfType(value))
                result = (bool)toBool.Invoke(null, new[] { value });
        }
        Flags[key] = result;
        return result;
    }

    public static void CompleteSet(string set)
    {
        if (!GameplayHooks.Enabled(GameplayHooks.Option.Visited) || string.IsNullOrWhiteSpace(set))
            return;
        try
        {
            LoadVisited();
            string file = VisitedFile();
            if (Visited.Add(set) && file != null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                File.AppendAllText(file, set + Environment.NewLine);
            }
        }
        catch (Exception ex) { GameplayHud.Report(ex); }
    }

    private static string VisitedFile()
    {
        string data = Environment.GetEnvironmentVariable("ROM_GAMEPLAY_DATA");
        return string.IsNullOrEmpty(data) ? null : Path.Combine(data, "Visited.txt");
    }

    private static void LoadVisited()
    {
        if (visitedLoaded)
            return;
        visitedLoaded = true;
        string path = VisitedFile();
        if (path != null && File.Exists(path))
            foreach (string set in File.ReadLines(path))
                Visited.Add(set);
    }

    internal static bool WasVisited(string set)
    {
        LoadVisited();
        return Visited.Contains(set);
    }

    internal static void Tick()
    {
        UpdateInventory();
        if (!GameplayHooks.Enabled(GameplayHooks.Option.Objective) || !GameAccess.Playing(GameAccess.Scene))
        {
            Objective = null;
            return;
        }
        if (Time.unscaledTime >= nextGoal)
        {
            nextGoal = Time.unscaledTime + .9f;
            RefreshGoals();
        }
    }

    private static void UpdateInventory()
    {
        if (!GameplayHooks.Enabled(GameplayHooks.Option.Inventory))
        {
            inventoryVisible = false;
            return;
        }
        object active = GameAccess.Get<object>(GameAccess.Type("InventoryMenu"), "singleton");
        bool visible = GameAccess.Get<bool>(active, "isVisible") && GameAccess.Get<bool>(active, "takeInput");
        if (!visible)
        {
            inventoryVisible = false;
            return;
        }
        var entries = GameAccess.Get<IDictionary>(active, "menuDictionary");
        if (entries == null)
            return;
        if (!inventoryVisible || !ReferenceEquals(inventory, active))
        {
            inventoryVisible = true;
            inventory = active;
            foreach (DictionaryEntry entry in entries)
                if (inventoryId != null && inventoryId == GameAccess.Get<string>(entry.Value, "id") &&
                    ItemObject(entry.Key) != null && ItemObject(entry.Key).activeInHierarchy)
                {
                    GameAccess.Call(active, "set_Selected", entry.Key);
                    GameAccess.Call(active, "HighlightSelection", true);
                    break;
                }
        }
        object selection = GameAccess.Get<object>(active, "selected");
        if (selection != null && entries.Contains(selection))
            inventoryId = GameAccess.Get<string>(entries[selection], "id") ?? inventoryId;
    }

    private static readonly System.Text.RegularExpressions.Regex LocalizedScript =
        new System.Text.RegularExpressions.Regex(@"[\u2e80-\u312f\u31a0-\u31ff\u3400-\u9fff\uac00-\ud7af\uf900-\ufaff\uff65-\uff9f]");

    internal static string LocationLabel(string value)
    {
        string label = GameplayHooks.Plain(value);
        if (!LocalizedScript.IsMatch(label))
            return label;
        object language = GameAccess.Get<object>(GameAccess.Type("LanguageManager"), "Localization");
        if (language != null && language.ToString() != "EN")
            return label;
        var parts = new List<string>();
        foreach (string part in label.Split('/'))
        {
            string text = LocalizedScript.Replace(part, "").Trim(' ', '\u3000', '\u3001', '\u3002', '\u30fb');
            if (text.Length > 0)
                parts.Add(text);
        }
        return string.Join(" / ", parts.ToArray());
    }

    private static void RefreshGoals()
    {
        Objective = null;
        Type markerType = GameAccess.Type("MapMarker");
        if (markerType == null)
            return;
        var names = new List<string>();
        foreach (var marker in Resources.FindObjectsOfTypeAll(markerType))
        {
            var set = GameAccess.Get<GameObject>(marker, "set");
            string label = LocationLabel(GameAccess.Get<string>(marker, "displayName"));
            if (set == null || label.Length == 0 || names.Contains(label))
                continue;
            if (StoryFlag("$" + set.name + "_goal") == true)
                names.Add(label);
        }
        if (names.Count > 0)
            Objective = string.Join("  /  ", names.ToArray());
    }
}
