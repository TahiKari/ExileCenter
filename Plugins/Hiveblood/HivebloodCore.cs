namespace Hiveblood
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.Numerics;
    using System.Runtime.InteropServices;
    using ExileCenter;
    using ExileCenter.Localization;
    using ExileCenter.Plugin;
    using ExileCenter.RemoteEnums;
    using ExileCenter.RemoteObjects.UiElement;
    using ExileCenter.Utils;
    using ImGuiNET;
    using Newtonsoft.Json;

    public sealed class HivebloodCore : PCore<HivebloodSettings>
    {
        private const int GainDedupSeconds = 4;

        private readonly HivebloodUiScanner scanner = new();
        private readonly List<long> scanGainsScratch = new();
        private readonly Dictionary<string, DateTime> recentGainKeys = new(StringComparer.Ordinal);
        private readonly Stopwatch gainSaveDebounce = Stopwatch.StartNew();
        private readonly Stopwatch uiScanTimer = Stopwatch.StartNew();
        private bool pendingTrackerSave;
        private int? crystals;
        private string character = string.Empty;
        private bool hasCurrentTotal;
        private bool savedHiveblood;
        private bool savedCrystals;

        private string HivebloodLabel => this.hasCurrentTotal
            ? $"Hiveblood  {(this.savedHiveblood ? "~" : "")}{this.Settings.EstimatedAmount:N0}" : "Hiveblood  —";
        private string CrystalLabel => OverlayLocalization.T("ui.hiveblood.crystals", "Atziri crystals")
            + "  " + (this.savedCrystals ? "~" : "") + (this.crystals?.ToString() ?? "—") + "/60";

        private string lastStatus = string.Empty;
        private Vector2 lastInventoryOverlayPosition;
        private bool hasLastInventoryOverlayPosition;
        private bool positionDummySeeded;

        private string SettingsPath => Path.Join(this.DllDirectory, "config", "settings.txt");

        public override void OnEnable(bool isGameOpened)
        {
            if (File.Exists(this.SettingsPath))
            {
                try
                {
                    var content = File.ReadAllText(this.SettingsPath);
                    this.Settings = JsonConvert.DeserializeObject<HivebloodSettings>(content) ?? new HivebloodSettings();
                }
                catch
                {
                    this.Settings = new HivebloodSettings();
                }
            }

            this.Settings.ByCharacter ??= new(StringComparer.Ordinal);
            // LootTracker can draw before the first in-game frame. Never guess between profiles.
            if (this.Settings.ByCharacter.Count == 1)
                this.SelectCharacter(this.Settings.ByCharacter.Keys.First());

            Core.DrawResourceCounters = this.DrawCounterControls;
        }

        public override void OnDisable()
        {
            Core.DrawResourceCounters = null;
            this.character = string.Empty;
            this.savedHiveblood = this.savedCrystals = false;
            this.crystals = null;
            this.hasCurrentTotal = false;
            this.FlushPendingTrackerSave(force: true);
            this.scanner.ResetProcess();
            this.SaveSettings();
        }

        public override void SaveSettings()
        {
            var dir = Path.GetDirectoryName(this.SettingsPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(this.SettingsPath, JsonConvert.SerializeObject(this.Settings, Formatting.Indented));
        }

        private void DrawCounterControls()
        {
            static void ContinueRow(string text, bool checkbox)
            {
                var width = ImGui.CalcTextSize(text).X + ImGui.GetStyle().ItemSpacing.X;
                if (checkbox) width += ImGui.GetFrameHeight() + ImGui.GetStyle().ItemInnerSpacing.X;
                if (ImGui.GetItemRectMax().X + width <= ImGui.GetCursorScreenPos().X + ImGui.GetContentRegionAvail().X)
                    ImGui.SameLine();
            }

            var title = OverlayLocalization.T("ui.hiveblood.ingame", "In game");
            ContinueRow(title, false);
            ImGui.TextUnformatted(title);
            var hive = this.HivebloodLabel;
            var temple = this.CrystalLabel;
            ContinueRow(hive, true);
            bool always = this.Settings.ShowHiveblood && (this.Settings.ShowAlways || !this.Settings.ShowOnlyWithInventory);
            if (ImGui.Checkbox(hive + "###hiveblood_overlay", ref always))
            {
                this.Settings.ShowHiveblood = always;
                this.Settings.ShowAlways = always;
                this.Settings.ShowOnlyWithInventory = false;
                this.QueueTrackerSave(immediate: true);
            }

            ContinueRow(temple, true);
            if (ImGui.Checkbox(temple + "###atziri_overlay", ref this.Settings.ShowCrystals))
                this.QueueTrackerSave(immediate: true);
        }

        public override void DrawSettings()
        {
            
            this.DrawSettingsTabs("HivebloodSettings",
                ("tracking", "Tracking", () =>
                {
                    ExileCenter.Utils.ImGuiHelper.WrappedText(
                        OverlayLocalization.T("ui.labels.tracks_hiveblood_syncs_from_genesis_tree_breach_popups_visit_the_tree_", "Check the counters to show permanently in game."));
                    this.DrawCounterControls();
                    bool inventoryOnly = this.Settings.ShowHiveblood && this.Settings.ShowOnlyWithInventory && !this.Settings.ShowAlways;
                    if (ImGui.Checkbox(OverlayLocalization.T("ui.hiveblood.inventory", "Only show Hiveblood with inventory open"), ref inventoryOnly))
                    {
                        this.Settings.ShowHiveblood = true;
                        this.Settings.ShowOnlyWithInventory = inventoryOnly;
                        this.Settings.ShowAlways = !inventoryOnly;
                        this.QueueTrackerSave(immediate: true);
                    }
                    ImGui.Checkbox(ExileCenter.Localization.OverlayLocalization.Title("ui.labels.warn_near_cap_100_000", "Warn near cap (100,000)", "Warn near cap (100,000)"), ref this.Settings.WarnNearCap);
                    ImGui.SliderInt(ExileCenter.Localization.OverlayLocalization.Title("ui.labels.warn_from_amount", "Warn from amount", "Warn from amount"), ref this.Settings.WarnThreshold, 80_000, 100_000);
                    ImGuiHelper.ToolTip(
                        ExileCenter.Localization.OverlayLocalization.T("ui.labels.above_the_threshold_the_overlay_text_turns_orange_red_and_blinks_it_is", "Above the threshold the overlay text turns orange-red and blinks. It is also shown while the inventory is closed (at the last in-inventory position)."));
                    ImGui.Checkbox(ExileCenter.Localization.OverlayLocalization.Title("ui.labels.show_gains_since_last_tree_sync", "Show gains since last tree sync", "Show gains since last tree sync"), ref this.Settings.ShowSessionGains);
                    this.DrawStatusBlock();
                }),
                ("appearance", "Appearance", () =>
                {
                    ImGui.SliderFloat(ExileCenter.Localization.OverlayLocalization.Title("ui.labels.font_scale", "Font scale", "Font scale"), ref this.Settings.OverlayFontScale, 0.75f, 1.6f, "%.2f");
                    
                    var anchorIndex = (int)this.Settings.OverlayAnchor;
                    if (ImGui.Combo(
                            ExileCenter.Localization.OverlayLocalization.Title("ui.labels.position_anchor", "Position anchor", "Position anchor"),
                            ref anchorIndex,
                            ExileCenter.Localization.OverlayLocalization.T("ui.labels.inventory_top_left_inventory_bottom_near_gold_custom_screen_position", "Inventory top-left\0Inventory bottom (near gold)\0Custom screen position\0")))
                    {
                        this.Settings.OverlayAnchor = (HivebloodOverlayAnchor)anchorIndex;
                    }
                    
                    ImGui.DragFloat2(
                        ExileCenter.Localization.OverlayLocalization.Title("ui.labels.offset_from_anchor_px", "Offset from anchor (px)", "Offset from anchor (px)"),
                        ref this.Settings.OverlayOffset,
                        1f,
                        -400f,
                        400f,
                        "%.0f");
                    ImGuiHelper.ToolTip(
                        ExileCenter.Localization.OverlayLocalization.T("ui.labels.bottom_anchor_left_edge_of_the_inventory_panel_just_above_the_gold_lin", "Bottom anchor: left edge of the inventory panel, just above the gold line. Drag X/Y to fine-tune."));
                    
                    ImGui.Checkbox(
                        ExileCenter.Localization.OverlayLocalization.Title("ui.labels.show_position_dummy_drag_then_disable", "Show position dummy (drag, then disable)", "Show position dummy (drag, then disable)"),
                        ref this.Settings.ShowPositionDummy);
                    ImGuiHelper.ToolTip(
                        ExileCenter.Localization.OverlayLocalization.T("ui.labels.shows_a_draggable_preview_in_game_and_saves_a_fixed_screen_position_sw", "Shows a draggable preview in-game and saves a fixed screen position. Switches to custom screen position."));
                    
                    if (this.Settings.ShowPositionDummy ||
                        this.Settings.OverlayAnchor == HivebloodOverlayAnchor.CustomScreen)
                    {
                        ImGui.DragFloat2(
                            ExileCenter.Localization.OverlayLocalization.Title("ui.labels.screen_position_px", "Screen position (px)", "Screen position (px)"),
                            ref this.Settings.OverlayScreenPosition,
                            1f,
                            0f,
                            4000f,
                            "%.0f");
                    }
                    ImGui.ColorEdit4(ExileCenter.Localization.OverlayLocalization.Title("ui.labels.text_color_4a69d0", "Text color", "Text color"), ref this.Settings.TextColor);
                }),
                ("diagnostics", "Diagnostics", () =>
                {
                    ImGui.Checkbox(ExileCenter.Localization.OverlayLocalization.Title("ui.labels.debug_status_line", "Debug status line", "Debug status line"), ref this.Settings.DebugStatusLine);
                    ImGui.SliderInt(ExileCenter.Localization.OverlayLocalization.Title("ui.labels.ui_scan_interval_ms", "UI scan interval (ms)", "UI scan interval (ms)"), ref this.Settings.ScanIntervalMs, 150, 1000);
                    ImGuiHelper.ToolTip(
                        ExileCenter.Localization.OverlayLocalization.T("ui.labels.how_often_the_plugin_reads_the_game_ui_tree_lower_values_react_faster_", "How often the plugin reads the game UI tree. Lower values react faster but use more CPU (default 300)."));
                    
                    if (ImGui.Button(ExileCenter.Localization.OverlayLocalization.Title("ui.labels.reset_tracker", "Reset tracker", "Reset tracker")))
                    {
                        this.Settings.ByCharacter.Remove(this.character);
                        this.savedHiveblood = this.savedCrystals = false;
                        this.Settings.EstimatedAmount = 0;
                        this.hasCurrentTotal = false;
                        this.crystals = null;
                        this.Settings.HasSyncedOnce = false;
                        this.Settings.LastTreeSyncUtc = DateTime.MinValue;
                        this.Settings.SessionGainSinceSync = 0;
                        this.recentGainKeys.Clear();
                        this.QueueTrackerSave(immediate: true);
                    }
                    
                    ImGui.SameLine();
                    if (ImGui.Button(ExileCenter.Localization.OverlayLocalization.Title("ui.labels.save_now", "Save now", "Save now")))
                    {
                        this.FlushPendingTrackerSave(force: true);
                        this.SaveSettings();
                    }
                }));
            
        }

        public override void DrawUI()
        {
            if (Core.States.GameCurrentState != GameStateTypes.InGameState)
            {
                return;
            }

            var game = Core.States.InGameStateObject;
            var gameUi = game.GameUi;
            // Restore the active profile independently of the two panel addresses and scan timer.
            if (!game.CurrentAreaInstance.Player.TryGetComponent<ExileCenter.RemoteObjects.Components.Player>(out var player)
                || string.IsNullOrWhiteSpace(player.Name))
                return;
            this.SelectCharacter(player.Name);
            if (gameUi.Address == IntPtr.Zero)
            {
                return;
            }

            if (!this.Settings.ShowPositionDummy)
            {
                this.positionDummySeeded = false;
            }

            var inventoryOpen = gameUi.RightPanel.IsVisible;
            var nearCap = this.IsCapWarningActive();
            var positioningDummy = this.Settings.ShowPositionDummy;

            if (this.ShouldScanUi(inventoryOpen, nearCap, positioningDummy))
            {
                this.UpdateTracker(gameUi.Address);
            }

            this.FlushPendingTrackerSave();
            if (!Core.Process.Foreground &&
                Process.GetCurrentProcess().MainWindowHandle != GetForegroundWindow())
            {
                return;
            }

            if (!this.ShouldDrawOverlay(inventoryOpen, positioningDummy) && !this.Settings.ShowCrystals)
            {
                return;
            }

            if (positioningDummy)
            {
                this.EnsurePositionDummySeeded(gameUi.RightPanel, inventoryOpen);
                this.DrawPositionDummy();
                return;
            }

            this.DrawOverlay(gameUi.RightPanel, inventoryOpen);
        }

        private bool ShouldScanUi(bool inventoryOpen, bool nearCap, bool positioningDummy)
        {
            var intervalMs = Math.Clamp(this.Settings.ScanIntervalMs, 150, 2000);
            if (inventoryOpen || positioningDummy || this.Settings.ShowAlways || nearCap)
            {
                intervalMs = Math.Min(intervalMs, 250);
            }
            else
            {
                intervalMs = Math.Max(intervalMs, 400);
            }

            if (this.uiScanTimer.ElapsedMilliseconds < intervalMs)
            {
                return false;
            }

            this.uiScanTimer.Restart();
            return true;
        }

        private void SelectCharacter(string name)
        {
            if (this.character == name) return;
            this.character = name;
            this.Settings.ByCharacter.TryGetValue(name, out var saved);
            this.savedHiveblood = this.hasCurrentTotal = saved?.Hiveblood is >= 0 and <= HivebloodSettings.HivebloodCap;
            this.Settings.HasSyncedOnce = this.hasCurrentTotal;
            this.Settings.EstimatedAmount = this.hasCurrentTotal ? saved!.Hiveblood!.Value : 0;
            this.Settings.LastTreeSyncUtc = saved?.LastTreeSyncUtc ?? DateTime.MinValue;
            this.Settings.SessionGainSinceSync = saved?.SessionGainSinceSync ?? 0;
            this.crystals = saved?.Crystals is >= 0 and <= 60 ? saved.Crystals : null;
            this.savedCrystals = this.crystals.HasValue;
            this.recentGainKeys.Clear();
            this.lastStatus = string.Empty;
        }

        private void UpdateTracker(IntPtr gameUiRoot)
        {
            this.scanner.TryScan(gameUiRoot, out var treeTotal, out var currentCrystals,
                out var treeVisible, out var templeVisible, this.scanGainsScratch, this.hasCurrentTotal);
            this.ApplyBalances(treeTotal, currentCrystals, treeVisible, templeVisible);
        }

        private void ApplyBalances(long? treeTotal, int? currentCrystals, bool treeVisible, bool templeVisible)
        {
            if (this.character.Length == 0) return;
            if (treeTotal == 0 && !treeVisible) treeTotal = null;
            if (currentCrystals == 0 && !templeVisible) currentCrystals = null;
            this.savedHiveblood = !treeTotal.HasValue && this.hasCurrentTotal;
            this.savedCrystals = !currentCrystals.HasValue && this.crystals.HasValue;
            var crystalChanged = currentCrystals.HasValue && currentCrystals != this.crystals;
            this.crystals = currentCrystals ?? this.crystals;
            var changed = crystalChanged;
            var treeSyncedThisFrame = false;
            if (treeTotal.HasValue)
            {
                this.hasCurrentTotal = true;
                this.scanGainsScratch.Clear();
                var total = Math.Clamp(treeTotal.Value, 0, HivebloodSettings.HivebloodCap);
                if (this.Settings.EstimatedAmount != total || !this.Settings.HasSyncedOnce)
                {
                    this.Settings.EstimatedAmount = total;
                    this.Settings.HasSyncedOnce = true;
                    this.Settings.LastTreeSyncUtc = DateTime.UtcNow;
                    this.Settings.SessionGainSinceSync = 0;
                    this.recentGainKeys.Clear();
                    changed = true;
                    treeSyncedThisFrame = true;
                    this.lastStatus = ExileCenter.Localization.OverlayLocalization.F("ui.hiveblood.synced", "Synchronised from the Genesis Tree: {0:N0}", total);
                }
            }

            if (!this.hasCurrentTotal) this.scanGainsScratch.Clear();
            foreach (var gain in this.scanGainsScratch)
            {
                var key = $"+{gain}";
                var now = DateTime.UtcNow;
                if (this.recentGainKeys.TryGetValue(key, out var seen) &&
                    (now - seen).TotalSeconds < GainDedupSeconds)
                {
                    this.recentGainKeys[key] = now;
                    continue;
                }

                this.recentGainKeys[key] = now;
                this.Settings.EstimatedAmount = Math.Clamp(
                    this.Settings.EstimatedAmount + gain,
                    0,
                    HivebloodSettings.HivebloodCap);
                this.Settings.SessionGainSinceSync += gain;
                if (!this.Settings.HasSyncedOnce)
                {
                    this.Settings.HasSyncedOnce = true;
                }

                changed = true;
                this.lastStatus = $"+{gain:N0} Hiveblood";
            }

            if (changed)
            {
                this.Settings.ByCharacter[this.character] = new HivebloodSettings.Balances
                {
                    Hiveblood = this.hasCurrentTotal ? this.Settings.EstimatedAmount : null,
                    Crystals = this.crystals,
                    LastTreeSyncUtc = this.Settings.LastTreeSyncUtc,
                    SessionGainSinceSync = this.Settings.SessionGainSinceSync,
                };
                this.QueueTrackerSave(immediate: treeSyncedThisFrame || crystalChanged);
            }
        }

        private void QueueTrackerSave(bool immediate)
        {
            this.pendingTrackerSave = true;
            if (immediate)
            {
                this.FlushPendingTrackerSave(force: true);
            }
        }

        private void FlushPendingTrackerSave(bool force = false)
        {
            if (!this.pendingTrackerSave)
            {
                return;
            }

            if (!force && this.gainSaveDebounce.Elapsed.TotalSeconds < 1.5)
            {
                return;
            }

            this.SaveSettings();
            this.pendingTrackerSave = false;
            this.gainSaveDebounce.Restart();
        }

        private bool ShouldDrawOverlay(bool inventoryOpen, bool positioningDummy)
        {
            if (positioningDummy)
            {
                return true;
            }

            if (!this.Settings.ShowHiveblood) return false;

            if (this.Settings.ShowOnlyWithInventory && !inventoryOpen && !this.Settings.ShowAlways)
            {
                if (!this.IsCapWarningActive())
                {
                    return false;
                }
            }

            return true;
        }

        private bool IsCapWarningActive() =>
            this.hasCurrentTotal &&
            this.Settings.WarnNearCap &&
            this.Settings.HasSyncedOnce &&
            this.Settings.EstimatedAmount >= this.Settings.WarnThreshold;

        private static float CapWarningBlinkAlpha()
        {
            // ~500 ms on / 500 ms dimmer
            return (Environment.TickCount / 500) % 2 == 0 ? 1f : 0.4f;
        }

        private void DrawOverlay(UiElementBase rightPanel, bool inventoryOpen)
        {
            var fg = ImGui.GetForegroundDrawList();
            var font = ImGui.GetFont();
            var scale = Math.Clamp(this.Settings.OverlayFontScale, 0.75f, 1.6f);
            var fontSize = ImGui.GetFontSize() * scale;

            var pos = this.ResolveOverlayPosition(rightPanel, inventoryOpen);
            var y = this.DrawCounters(fg, font, fontSize, scale, pos, this.ShouldDrawOverlay(inventoryOpen, false)).Y;

            if (this.Settings.DebugStatusLine && !string.IsNullOrEmpty(this.lastStatus))
            {
                var shadow = ImGui.ColorConvertFloat4ToU32(this.Settings.ShadowColor);
                var debugPos = pos + new Vector2(0f, y);
                this.DrawShadowedText(
                    fg,
                    font,
                    fontSize * 0.8f,
                    debugPos,
                    shadow,
                    ImGui.ColorConvertFloat4ToU32(new Vector4(0.7f, 0.7f, 0.7f, 1f)),
                    this.lastStatus);
            }
        }

        private void DrawPositionDummy()
        {
            var fg = ImGui.GetForegroundDrawList();
            var font = ImGui.GetFont();
            var scale = Math.Clamp(this.Settings.OverlayFontScale, 0.75f, 1.6f);
            var fontSize = ImGui.GetFontSize() * scale;

            var pos = this.Settings.OverlayScreenPosition;
            var size = this.DrawCounters(fg, font, fontSize, scale, pos, this.Settings.ShowHiveblood || !this.Settings.ShowCrystals);
            var blockWidth = size.X;
            var blockHeight = size.Y;

            var outlineMin = pos - new Vector2(4f, 4f);
            var outlineMax = pos + new Vector2(blockWidth, blockHeight) + new Vector2(4f, 4f);
            fg.AddRect(
                outlineMin,
                outlineMax,
                ImGuiHelper.Color(new Vector4(0.4f, 0.85f, 1f, 0.85f)),
                4f,
                ImDrawFlags.None,
                1.5f);

            var hint = ExileCenter.Localization.OverlayLocalization.T("ui.labels.drag_to_move_disable_dummy_in_settings_when_done", "Drag to move. Disable dummy in settings when done.");
            var hintSize = ImGui.CalcTextSize(hint);
            var hintPos = new Vector2(pos.X, pos.Y - hintSize.Y - 6f);
            fg.AddText(hintPos + Vector2.One, ImGuiHelper.Color(new Vector4(0f, 0f, 0f, 0.9f)), hint);
            fg.AddText(hintPos, ImGuiHelper.Color(new Vector4(0.75f, 0.9f, 1f, 0.95f)), hint);

            ImGui.SetNextWindowPos(pos, ImGuiCond.Always);
            ImGui.SetNextWindowSize(new Vector2(blockWidth + 8f, blockHeight + 8f), ImGuiCond.Always);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
            ImGui.PushStyleColor(ImGuiCol.WindowBg, Vector4.Zero);

            if (!ExileCenter.Ui.ImGuiTheme.BeginWindow(
                    "###HivebloodPositionDummy",
                    ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoMove |
                    ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoBackground))
            {
                ImGui.PopStyleColor();
                ImGui.PopStyleVar(2);
                ImGui.End();
                return;
            }

            ImGui.InvisibleButton("##drag", new Vector2(blockWidth + 8f, blockHeight + 8f));
            if (ImGui.IsItemActive() && ImGui.IsMouseDragging(ImGuiMouseButton.Left))
            {
                this.Settings.OverlayScreenPosition += ImGui.GetIO().MouseDelta;
            }

            var saveSettings = ImGui.IsItemDeactivated();
            ImGui.End();
            ImGui.PopStyleColor();
            ImGui.PopStyleVar(2);

            if (saveSettings)
            {
                this.Settings.OverlayAnchor = HivebloodOverlayAnchor.CustomScreen;
                this.Settings.OverlayOffset = Vector2.Zero;
                this.lastInventoryOverlayPosition = this.Settings.OverlayScreenPosition;
                this.hasLastInventoryOverlayPosition = true;
                this.SaveSettings();
            }
        }

        private void BuildOverlayLines(out string line1, out string? line2)
        {
            line2 = null;
            line1 = this.HivebloodLabel;
            if (!this.hasCurrentTotal) return;
            if (this.Settings.ShowSessionGains && this.Settings.SessionGainSinceSync > 0)
            {
                line2 = ExileCenter.Localization.OverlayLocalization.F("ui.hiveblood.gains", "(+{0:N0} since synchronisation)", this.Settings.SessionGainSinceSync);
            }
        }

        private Vector4 ResolveOverlayColor()
        {
            var color = this.Settings.TextColor;
            if (this.IsCapWarningActive())
            {
                color = new Vector4(1f, 0.45f, 0.35f, 1f);
                color.W *= CapWarningBlinkAlpha();
            }

            return color;
        }

        private Vector2 DrawCounters(
            ImDrawListPtr fg,
            ImFontPtr font,
            float fontSize,
            float scale,
            Vector2 pos,
            bool showHiveblood)
        {
            float width = 0f, y = 0f;
            var shadow = ImGui.ColorConvertFloat4ToU32(this.Settings.ShadowColor);
            void DrawLine(string label, Vector4 color, float factor = 1f)
            {
                this.DrawShadowedText(fg, font, fontSize * factor, pos + new Vector2(0f, y),
                    shadow, ImGui.ColorConvertFloat4ToU32(color), label);
                width = MathF.Max(width, ImGui.CalcTextSize(label).X * scale * factor);
                y += fontSize * factor + 2f;
            }

            if (showHiveblood)
            {
                this.BuildOverlayLines(out var line1, out var line2);
                var color = this.ResolveOverlayColor();
                DrawLine(line1, color);
                if (!string.IsNullOrEmpty(line2)) DrawLine(line2, color, 0.9f);
            }
            if (this.Settings.ShowCrystals)
                DrawLine(this.CrystalLabel, new Vector4(1f, 0.8f, 0.38f, 1f));
            return new Vector2(width, y);
        }

        private void EnsurePositionDummySeeded(UiElementBase rightPanel, bool inventoryOpen)
        {
            if (this.positionDummySeeded)
            {
                return;
            }

            if (this.Settings.OverlayAnchor != HivebloodOverlayAnchor.CustomScreen)
            {
                if (inventoryOpen && rightPanel.Size.X > 0f)
                {
                    this.Settings.OverlayScreenPosition = this.ResolveInventoryAnchorPosition(rightPanel);
                }
                else if (this.hasLastInventoryOverlayPosition)
                {
                    this.Settings.OverlayScreenPosition = this.lastInventoryOverlayPosition;
                }

                this.Settings.OverlayAnchor = HivebloodOverlayAnchor.CustomScreen;
                this.Settings.OverlayOffset = Vector2.Zero;
            }

            this.positionDummySeeded = true;
        }

        private void DrawShadowedText(
            ImDrawListPtr draw,
            ImFontPtr font,
            float fontSize,
            Vector2 pos,
            uint shadowColor,
            uint textColor,
            string text)
        {
            draw.AddText(font, fontSize, pos + new Vector2(1f, 1f), shadowColor, text);
            draw.AddText(font, fontSize, pos, textColor, text);
        }

        private void DrawStatusBlock()
        {
            ImGui.TextDisabled(ExileCenter.Localization.OverlayLocalization.T("ui.labels.tracker", "Tracker"));
            ImGui.BulletText(this.Settings.HasSyncedOnce
                ? ExileCenter.Localization.OverlayLocalization.F("ui.hiveblood.amount", "Estimated amount: {0:N0}", this.Settings.EstimatedAmount)
                : ExileCenter.Localization.OverlayLocalization.T("ui.hiveblood.unset", "Not synchronised yet"));
            if (this.Settings.LastTreeSyncUtc != DateTime.MinValue)
            {
                ImGui.BulletText(
                    ExileCenter.Localization.OverlayLocalization.F("ui.hiveblood.last", "Last tree synchronisation: {0:g}", this.Settings.LastTreeSyncUtc.ToLocalTime()));
            }

            if (this.Settings.SessionGainSinceSync > 0)
            {
                ImGui.BulletText(
                    ExileCenter.Localization.OverlayLocalization.F("ui.hiveblood.since", "Gains since synchronisation: +{0:N0}", this.Settings.SessionGainSinceSync));
            }

            if (!string.IsNullOrEmpty(this.lastStatus))
            {
                ImGui.TextDisabled(this.lastStatus);
            }
        }

        private Vector2 ResolveOverlayPosition(UiElementBase rightPanel, bool inventoryOpen)
        {
            if (this.Settings.OverlayAnchor == HivebloodOverlayAnchor.CustomScreen)
            {
                return this.Settings.OverlayScreenPosition + this.Settings.OverlayOffset;
            }

            if (!inventoryOpen)
            {
                if (this.hasLastInventoryOverlayPosition)
                {
                    return this.lastInventoryOverlayPosition;
                }

                return this.Settings.OverlayScreenPosition + this.Settings.OverlayOffset;
            }

            var pos = this.ResolveInventoryAnchorPosition(rightPanel);
            this.lastInventoryOverlayPosition = pos;
            this.hasLastInventoryOverlayPosition = true;
            return pos;
        }

        private Vector2 ResolveInventoryAnchorPosition(UiElementBase rightPanel)
        {
            var panelPos = rightPanel.Position;
            var panelSize = rightPanel.Size;
            var basePos = this.Settings.OverlayAnchor switch
            {
                HivebloodOverlayAnchor.InventoryBottomNearGold => panelPos + new Vector2(6f, panelSize.Y - 32f),
                _ => panelPos,
            };

            return basePos + this.Settings.OverlayOffset;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();
    }
}
