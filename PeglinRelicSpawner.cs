using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx;
using HarmonyLib;
using Relics;
using UnityEngine;

namespace PeglinRelicSpawner;

[BepInPlugin(PluginGuid, PluginName, PluginVersion)]
public sealed class RelicSpawnerPlugin : BaseUnityPlugin
{
    private const string PluginGuid = "jj.peglin.relicspawner";
    private const string PluginName = "Peglin Relic Spawner";
    private const string PluginVersion = "0.2.0";

    private const float RelicIconSize = 56f;

    private static RelicSpawnerPlugin _instance;
    private static RelicManager _capturedRelicManager;
    private readonly List<Relic> _allRelics = new();

    private readonly Dictionary<RelicEffect, RelicIcon> _iconCache = new();
    private readonly HashSet<RelicEffect> _missingIconLogged = new();

    private Harmony _harmony;
    private bool _hideAlreadyOwned = true;

    private RelicManager _relicManager;
    private Vector2 _scroll;
    private string _search = "";

    private bool _visible;

    private Rect _windowRect = new(80, 80, 680, 720);

    private void Awake()
    {
        _instance = this;

        _harmony = new Harmony(PluginGuid);
        _harmony.PatchAll(typeof(RelicSpawnerPlugin).Assembly);

        Logger.LogInfo($"{PluginName} loaded and Harmony patches applied.");
    }

    private void Update()
    {
        if (!_visible && Input.GetKeyDown(KeyCode.F8))
        {
            _visible = true;
            RefreshRelics();
        }
    }

    private void OnDestroy()
    {
        _harmony?.UnpatchSelf();

        if (_instance == this)
            _instance = null;
    }

    private void OnGUI()
    {
        if (!_visible)
            return;

        if (HandleMenuHotkeys())
            return;

        _windowRect = GUI.Window(
            0x51504C,
            _windowRect,
            DrawWindow,
            "Peglin Relic Spawner"
        );
    }

    private bool HandleMenuHotkeys()
    {
        var e = Event.current;

        if (e == null)
            return false;

        if (e.type == EventType.KeyDown)
            if (e.keyCode == KeyCode.F8 || e.keyCode == KeyCode.Escape)
            {
                CloseMenu();
                e.Use();
                return true;
            }

        return false;
    }

    private void CloseMenu()
    {
        _visible = false;

        GUI.FocusControl(null);
        GUIUtility.keyboardControl = 0;
        GUIUtility.hotControl = 0;
    }

    private void DrawWindow(int id)
    {
        GUILayout.Label("Press Escape to close.");

        GUILayout.BeginHorizontal();

        if (GUILayout.Button("Refresh", GUILayout.Width(100))) RefreshRelics();

        if (GUILayout.Button("Close", GUILayout.Width(100)))
        {
            CloseMenu();
            GUILayout.EndHorizontal();
            GUI.DragWindow();
            return;
        }

        _hideAlreadyOwned = GUILayout.Toggle(
            _hideAlreadyOwned,
            "Hide already-owned relics",
            GUILayout.Width(180)
        );

        GUILayout.EndHorizontal();

        GUILayout.Space(8);

        if (_relicManager == null)
        {
            GUILayout.Label("No active RelicManager found.");
            GUILayout.Label("Start or continue a run, then press Refresh.");
            GUI.DragWindow();
            return;
        }

        GUILayout.Label($"Relics found: {_allRelics.Count}");

        GUILayout.BeginHorizontal();
        GUILayout.Label("Search:", GUILayout.Width(55));
        _search = GUILayout.TextField(_search ?? "");
        GUILayout.EndHorizontal();

        GUILayout.Space(8);

        _scroll = GUILayout.BeginScrollView(_scroll);

        foreach (var relic in FilterRelics()) DrawRelicRow(relic);

        GUILayout.EndScrollView();

        GUI.DragWindow();
    }

    private void DrawRelicRow(Relic relic)
    {
        var displayName = GetRelicDisplayName(relic);
        var effectName = relic.effect.ToString();
        var rarity = relic.globalRarity.ToString();

        var owned = IsRelicOwned(relic);

        GUILayout.BeginHorizontal("box", GUILayout.Height(68));

        var iconRect = GUILayoutUtility.GetRect(
            RelicIconSize,
            RelicIconSize,
            GUILayout.Width(RelicIconSize),
            GUILayout.Height(RelicIconSize)
        );

        DrawRelicIcon(iconRect, relic);

        GUILayout.BeginVertical();
        GUILayout.Label(displayName);
        GUILayout.Label($"{effectName} | {rarity}" + (owned ? " | OWNED" : ""));
        GUILayout.EndVertical();

        GUILayout.FlexibleSpace();

        GUI.enabled = !owned;

        if (GUILayout.Button("Add", GUILayout.Width(90), GUILayout.Height(50))) TryAddRelic(relic);

        GUI.enabled = true;

        GUILayout.EndHorizontal();
    }

    private void DrawRelicIcon(Rect rect, Relic relic)
    {
        var icon = GetRelicIcon(relic);

        if (icon.Sprite != null)
        {
            DrawSprite(rect, icon.Sprite);
            return;
        }

        if (icon.Texture != null)
        {
            GUI.DrawTexture(rect, icon.Texture, ScaleMode.ScaleToFit, true);
            return;
        }

        GUI.Box(rect, "?");
    }

    private RelicIcon GetRelicIcon(Relic relic)
    {
        if (relic == null)
            return default;

        if (_iconCache.TryGetValue(relic.effect, out var cached))
            return cached;

        var icon = FindRelicIconViaReflection(relic);

        _iconCache[relic.effect] = icon;

        if (!icon.HasIcon && _missingIconLogged.Add(relic.effect))
            Logger.LogWarning($"No icon found for relic: {GetRelicDisplayName(relic)} / {relic.effect}");

        return icon;
    }

    private RelicIcon FindRelicIconViaReflection(Relic relic)
    {
        var type = relic.GetType();

        var flags =
            BindingFlags.Instance |
            BindingFlags.Public |
            BindingFlags.NonPublic;

        List<MemberInfo> candidates = new();

        candidates.AddRange(type.GetFields(flags));
        candidates.AddRange(type.GetProperties(flags).Where(p => p.GetIndexParameters().Length == 0));

        foreach (var member in candidates.OrderByDescending(m => LooksLikeIconMember(m.Name)))
        {
            object value = null;

            try
            {
                switch (member)
                {
                    case FieldInfo field:
                        value = field.GetValue(relic);
                        break;

                    case PropertyInfo property:
                        if (property.CanRead)
                            value = property.GetValue(relic, null);
                        break;
                }
            }
            catch
            {
                continue;
            }

            if (value is Sprite sprite)
            {
                Logger.LogInfo($"Using Sprite icon member for {relic.effect}: {member.Name}");
                return new RelicIcon
                {
                    Sprite = sprite
                };
            }

            if (value is Texture texture)
            {
                Logger.LogInfo($"Using Texture icon member for {relic.effect}: {member.Name}");
                return new RelicIcon
                {
                    Texture = texture
                };
            }
        }

        return default;
    }

    private static bool LooksLikeIconMember(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;

        var lower = name.ToLowerInvariant();

        return lower.Contains("icon") ||
               lower.Contains("sprite") ||
               lower.Contains("image") ||
               lower.Contains("art") ||
               lower.Contains("texture") ||
               lower.Contains("display");
    }

    private static void DrawSprite(Rect rect, Sprite sprite)
    {
        if (sprite == null || sprite.texture == null)
        {
            GUI.Box(rect, "?");
            return;
        }

        var texture = sprite.texture;
        var textureRect = sprite.textureRect;

        var uv = new Rect(
            textureRect.x / texture.width,
            textureRect.y / texture.height,
            textureRect.width / texture.width,
            textureRect.height / texture.height
        );

        GUI.DrawTextureWithTexCoords(rect, texture, uv, true);
    }

    private IEnumerable<Relic> FilterRelics()
    {
        var s = (_search ?? "").Trim();

        foreach (var relic in _allRelics)
        {
            if (relic == null)
                continue;

            var owned = IsRelicOwned(relic);

            if (_hideAlreadyOwned && owned)
                continue;

            var displayName = GetRelicDisplayName(relic);
            var effectName = relic.effect.ToString();

            if (string.IsNullOrWhiteSpace(s) ||
                displayName.IndexOf(s, StringComparison.OrdinalIgnoreCase) >= 0 ||
                effectName.IndexOf(s, StringComparison.OrdinalIgnoreCase) >= 0)
                yield return relic;
        }
    }

    private void CaptureRelicManager(RelicManager manager, string source)
    {
        if (manager == null)
            return;

        if (!ReferenceEquals(_capturedRelicManager, manager))
            Logger.LogInfo($"Captured RelicManager from {source}: {manager}");

        _capturedRelicManager = manager;
        _relicManager = manager;
    }

    private void RefreshRelics()
    {
        _allRelics.Clear();

        _relicManager = _capturedRelicManager;

        if (_relicManager == null)
        {
            Logger.LogWarning("No captured RelicManager yet. Trigger a relic reward/shop/relic add, then refresh.");
            return;
        }

        foreach (var relic in FindRelicsFromRelicManager(_relicManager))
        {
            if (relic == null)
                continue;

            if (_allRelics.Any(r => r.effect == relic.effect))
                continue;

            _allRelics.Add(relic);
        }

        _allRelics.Sort((a, b) =>
            string.Compare(
                GetRelicDisplayName(a),
                GetRelicDisplayName(b),
                StringComparison.OrdinalIgnoreCase
            )
        );

        Logger.LogInfo($"Found {_allRelics.Count} relics from captured RelicManager.");
    }

    private IEnumerable<Relic> FindRelicsFromRelicManager(RelicManager manager)
    {
        string[] knownPoolFieldNames =
        {
            "CommonRelicPool",
            "RareRelicPool",
            "BossRelicPool",
            "RareScenarioRelicPool",
            "UnavailableRelicPool"
        };

        foreach (var fieldName in knownPoolFieldNames)
        {
            var field = AccessTools.Field(typeof(RelicManager), fieldName);

            if (field == null)
            {
                Logger.LogWarning($"Could not find RelicManager field: {fieldName}");
                continue;
            }

            var value = field.GetValue(manager);

            if (value is List<Relic> relicList)
            {
                Logger.LogInfo($"Reading {fieldName}, count={relicList.Count}");

                foreach (var relic in relicList)
                    yield return relic;
            }
            else if (value is Relic[] relicArray)
            {
                Logger.LogInfo($"Reading {fieldName}, count={relicArray.Length}");

                foreach (var relic in relicArray)
                    yield return relic;
            }
            else
            {
                Logger.LogWarning(
                    $"{fieldName} exists but is not List<Relic> or Relic[]. Actual type: {value?.GetType().FullName ?? "<null>"}");
            }
        }

        var flags =
            BindingFlags.Instance |
            BindingFlags.Public |
            BindingFlags.NonPublic;

        foreach (var field in typeof(RelicManager).GetFields(flags))
        {
            var value = field.GetValue(manager);

            if (value is List<Relic> relicList)
            {
                Logger.LogInfo($"Fallback reading relic list field: {field.Name}, count={relicList.Count}");

                foreach (var relic in relicList)
                    yield return relic;
            }
            else if (value is Relic[] relicArray)
            {
                Logger.LogInfo($"Fallback reading relic array field: {field.Name}, count={relicArray.Length}");

                foreach (var relic in relicArray)
                    yield return relic;
            }
        }
    }

    private IEnumerable<Relic> FindRelicsFromRelicSetObject(object relicSet)
    {
        var flags =
            BindingFlags.Instance |
            BindingFlags.Public |
            BindingFlags.NonPublic;

        foreach (var field in relicSet.GetType().GetFields(flags))
        {
            var value = field.GetValue(relicSet);

            if (value is List<Relic> relicList)
            {
                Logger.LogInfo($"Reading RelicSet list field: {field.Name}, count={relicList.Count}");

                foreach (var relic in relicList)
                    yield return relic;
            }
            else if (value is Relic[] relicArray)
            {
                Logger.LogInfo($"Reading RelicSet array field: {field.Name}, count={relicArray.Length}");

                foreach (var relic in relicArray)
                    yield return relic;
            }
        }
    }

    private bool IsRelicOwned(Relic relic)
    {
        if (_relicManager == null || relic == null)
            return false;

        try
        {
            return _relicManager.RelicEffectActive(relic.effect);
        }
        catch
        {
            return false;
        }
    }

    private void TryAddRelic(Relic relic)
    {
        if (_relicManager == null)
        {
            Logger.LogWarning("Cannot add relic: RelicManager is null.");
            return;
        }

        if (relic == null)
        {
            Logger.LogWarning("Cannot add relic: relic is null.");
            return;
        }

        if (IsRelicOwned(relic))
        {
            Logger.LogInfo($"Relic already owned, skipping: {GetRelicDisplayName(relic)} / {relic.effect}");
            return;
        }

        try
        {
            Logger.LogInfo($"Adding relic: {GetRelicDisplayName(relic)} / {relic.effect}");
            _relicManager.AddRelic(relic);
        }
        catch (Exception ex)
        {
            Logger.LogError($"Failed to add relic {GetRelicDisplayName(relic)} / {relic.effect}: {ex}");
        }
    }

    private static string GetRelicDisplayName(Relic relic)
    {
        if (relic == null)
            return "<null>";

        if (!string.IsNullOrWhiteSpace(relic.englishDisplayName))
            return relic.englishDisplayName;

        return relic.effect.ToString();
    }

    private struct RelicIcon
    {
        public Sprite Sprite;
        public Texture Texture;

        public bool HasIcon => Sprite != null || Texture != null;
    }

    [HarmonyPatch(typeof(RelicManager), nameof(RelicManager.AddRelic))]
    private static class RelicManager_AddRelic_CapturePatch
    {
        private static void Prefix(RelicManager __instance, Relic relic)
        {
            var relicName = relic == null
                ? "<null relic>"
                : $"{relic.englishDisplayName} / {relic.effect}";

            _instance?.CaptureRelicManager(__instance, $"AddRelic({relicName})");
        }
    }

    [HarmonyPatch(typeof(RelicManager), nameof(RelicManager.GetRelicOfRarity))]
    private static class RelicManager_GetRelicOfRarity_CapturePatch
    {
        private static void Prefix(RelicManager __instance)
        {
            _instance?.CaptureRelicManager(__instance, "GetRelicOfRarity");
        }
    }

    [HarmonyPatch(typeof(RelicManager), nameof(RelicManager.GetMultipleRelicsOfRarity))]
    private static class RelicManager_GetMultipleRelicsOfRarity_CapturePatch
    {
        private static void Prefix(RelicManager __instance)
        {
            _instance?.CaptureRelicManager(__instance, "GetMultipleRelicsOfRarity");
        }
    }

    [HarmonyPatch(typeof(RelicManager), nameof(RelicManager.GetMultipleCommonRelicsWithRareChance))]
    private static class RelicManager_GetMultipleCommonRelicsWithRareChance_CapturePatch
    {
        private static void Prefix(RelicManager __instance)
        {
            _instance?.CaptureRelicManager(__instance, "GetMultipleCommonRelicsWithRareChance");
        }
    }
}