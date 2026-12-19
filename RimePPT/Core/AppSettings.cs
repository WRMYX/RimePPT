using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using RimePPT.Core.Ink;

namespace RimePPT.Core
{
    /// <summary>放映工具栏背景材质。</summary>
    public enum ToolbarMaterial
    {
        Solid = 0,
        Acrylic = 1,
        Mica = 2,
        MicaAlt = 3,
    }

    /// <summary>笔迹预设颜色（名称 → ARGB 四字节）。</summary>
    public static class PenPalette
    {
        public static readonly (string Name, byte[] Argb)[] Presets =
        {
            ("red", new byte[] { 0xFF, 0xE8, 0x11, 0x23 }),
            ("blue", new byte[] { 0xFF, 0x00, 0x78, 0xD4 }),
            ("green", new byte[] { 0xFF, 0x10, 0x7C, 0x10 }),
            ("orange", new byte[] { 0xFF, 0xF7, 0x63, 0x0C }),
            ("purple", new byte[] { 0xFF, 0x8B, 0x5C, 0xF6 }),
            ("black", new byte[] { 0xFF, 0x1B, 0x1B, 0x1B }),
        };

        public static byte[] GetArgb(string name)
        {
            foreach (var (name2, argb) in Presets)
            {
                if (string.Equals(name2, name, StringComparison.OrdinalIgnoreCase))
                {
                    return argb;
                }
            }
            return Presets[0].Argb;
        }
    }

    /// <summary>
    /// 应用设置：JSON 持久化于 %LOCALAPPDATA%\RimePPT\settings.json，
    /// 静态单例 + SettingsChanged 通知（在 UI 线程触发）。
    /// </summary>
    public sealed class AppSettings
    {
        private static readonly object Lock = new();
        private static AppSettings? _instance;
        public static bool IsFreshInstallation { get; private set; }

        public static AppSettings Instance => _instance ??= Load();

        /// <summary>任何设置变更并保存后触发（改属性后需手动调用 Save()）。</summary>
        public static event EventHandler? SettingsChanged;

        public int ToolbarBackgroundOpacity { get; set; } = 100;
        public bool ToolbarMaterialExperimentEnabled { get; set; }
        public ToolbarMaterial ToolbarMaterial { get; set; } = ToolbarMaterial.Solid;
        public int ToolbarMaterialIntensity { get; set; } = 80;
        public bool ToolbarMaterialTransitionEnabled { get; set; } = true;
        [System.Text.Json.Serialization.JsonIgnore]
        public ToolbarMaterial EffectiveToolbarMaterial =>
            DeveloperModeEnabled && ToolbarMaterialExperimentEnabled ? ToolbarMaterial : ToolbarMaterial.Solid;
        public bool UseSelectionArrow { get; set; }
        public bool CollapseAllBottomToolbars { get; set; } = true;
        public string Theme { get; set; } = "auto"; // light / dark / auto（跟随系统）
        public bool TouchFriendlyTrayMenu { get; set; } = true;
        public bool ShowToolbarText { get; set; } = true;
        public ToolbarEntranceOrder EntranceOrder { get; set; } = ToolbarEntranceOrder.SidesFirst;
        public bool CheckGitHubUpdatesOnStartup { get; set; } = false;
        public string GitHubDownloadSourceId { get; set; } = "direct";
        public List<string> GitHubCustomDownloadSources { get; set; } = new();
        public string GitHubCustomDownloadSource { get; set; } = "";
        public int EdgeMargin { get; set; } = 6;
        public string PenColor { get; set; } = "red";
        public double PenThickness { get; set; } = 4;
        public bool SmartShapesEnabled { get; set; } = true;
        public InkLineStyle PenLineStyle { get; set; }
        public InkShape PenShape { get; set; }
        public HashSet<ToolbarCommand>? VisibleToolbarCommands { get; set; }
        public Dictionary<ToolbarLayout, List<ToolbarCommand>>? ToolbarCommandsByLayout { get; set; }
        public Dictionary<ToolbarLayout, List<string>> ToolbarItemOrderByLayout { get; set; } = new();
        public static string CommandKey(ToolbarCommand command) => "command:" + command;
        public IReadOnlyList<string> GetToolbarItemOrder(ToolbarLayout layout)
        {
            var available = GetToolbarCommands(layout).Select(CommandKey)
                .Concat(QuickLaunchEntries.Where(x => x.IsPinned(layout)).Select(x => "launcher:" + x.Id)).ToList();
            ToolbarItemOrderByLayout ??= new();
            var previous = ToolbarItemOrderByLayout.TryGetValue(layout, out var order) ? order : new List<string>();
            var normalized = ToolbarLayoutItem.Normalize(previous ?? new(), available);
            ToolbarItemOrderByLayout[layout] = normalized;
            return normalized.AsReadOnly();
        }
        public bool SyncSideToolbars { get; set; }
        public bool SyncBottomSideToolbars { get; set; }
        public bool AutoHideUndoRedo { get; set; } = true;

        internal static ToolbarLayout? Peer(ToolbarLayout layout) => layout switch
        {
            ToolbarLayout.LeftRail => ToolbarLayout.RightRail,
            ToolbarLayout.RightRail => ToolbarLayout.LeftRail,
            ToolbarLayout.BottomLeft => ToolbarLayout.BottomRight,
            ToolbarLayout.BottomRight => ToolbarLayout.BottomLeft,
            _ => null
        };
        internal bool Linked(ToolbarLayout layout) => layout switch
        {
            ToolbarLayout.LeftRail or ToolbarLayout.RightRail => SyncSideToolbars,
            ToolbarLayout.BottomLeft or ToolbarLayout.BottomRight => SyncBottomSideToolbars,
            _ => false
        };
        internal void Link(ToolbarLayout source, bool enabled)
        {
            if (Peer(source) is null) return;
            if (source is ToolbarLayout.LeftRail or ToolbarLayout.RightRail) SyncSideToolbars = enabled;
            else SyncBottomSideToolbars = enabled;
            if (enabled) SetToolbarItemOrder(source, GetToolbarItemOrder(source));
        }

        public void SetToolbarItemOrder(ToolbarLayout layout, IEnumerable<string> keys)
        {
            var selected = keys.Distinct().ToList();
            var commands = ToolbarConfiguration.Commands.Select(x => x.Command)
                .Where(x => selected.Contains(CommandKey(x))).OrderBy(x => selected.IndexOf(CommandKey(x))).ToList();
            SetToolbarCommands(layout, commands);
            void Apply(ToolbarLayout position)
            {
                foreach (var entry in QuickLaunchEntries)
                    entry.Pin(position, selected.Contains("launcher:" + entry.Id));
                ToolbarItemOrderByLayout ??= new();
                ToolbarItemOrderByLayout[position] = new(selected);
                GetToolbarItemOrder(position);
            }
            Apply(layout);
            if (Linked(layout) && Peer(layout) is { } peer) Apply(peer);
        }
        public HashSet<string>? VisibleToolItems { get; set; }
        public List<QuickLaunchEntry> QuickLaunchEntries { get; set; } = new();
        public bool IsToolbarVisible(ToolbarCommand command) => VisibleToolbarCommands?.Contains(command) ?? command <= ToolbarCommand.Redo;
        public bool IsToolVisible(string key) => VisibleToolItems?.Contains(key) ?? true;
        public IReadOnlyList<ToolbarCommand> GetToolbarCommands(ToolbarLayout layout)
        {
            if (ToolbarCommandsByLayout?.ContainsKey(layout) != true) NormalizeToolbarConfiguration();
            return ToolbarCommandsByLayout![layout].AsReadOnly();
        }
        public void SetToolbarCommands(ToolbarLayout layout, IEnumerable<ToolbarCommand> commands)
        {
            if (!Enum.IsDefined(layout)) throw new ArgumentOutOfRangeException(nameof(layout));
            NormalizeToolbarConfiguration();
            ToolbarCommandsByLayout![layout] = ToolbarConfiguration.Normalize(layout, commands);
            if (Linked(layout) && Peer(layout) is { } peer)
                ToolbarCommandsByLayout[peer] = new(ToolbarCommandsByLayout[layout]);
        }
        internal void AddToolbarCommand(ToolbarLayout layout, ToolbarCommand command)
        {
            var commands = GetToolbarCommands(layout).ToList();
            if (commands.Contains(command) || !ToolbarConfiguration.IsAvailable(layout, command)) return;
            if (command != ToolbarCommand.CollapseToolbar || layout != ToolbarLayout.BottomCenter)
            {
                commands.Add(command);
                SetToolbarCommands(layout, commands);
                return;
            }
            var order = GetToolbarItemOrder(layout).ToList();
            int index = order.IndexOf(CommandKey(ToolbarCommand.ExitShow));
            order.Insert(index >= 0 ? index : order.Count, CommandKey(command));
            commands.Add(command);
            SetToolbarCommands(layout, commands);
            SetToolbarItemOrder(layout, order);
        }

        private void NormalizeToolbarConfiguration()
        {
            bool migrate = ToolbarCommandsByLayout is null;
            ToolbarCommandsByLayout ??= new();
            foreach (ToolbarLayout layout in Enum.GetValues<ToolbarLayout>())
            {
                if (ToolbarCommandsByLayout.TryGetValue(layout, out var commands))
                    ToolbarCommandsByLayout[layout] = ToolbarConfiguration.Normalize(layout, commands);
                else ToolbarCommandsByLayout[layout] = migrate && VisibleToolbarCommands is not null
                    ? ToolbarConfiguration.Normalize(layout, ToolbarConfiguration.LegacyCandidates(layout).Where(IsToolbarVisible))
                    : ToolbarConfiguration.Defaults(layout);
            }
            foreach (var layout in ToolbarCommandsByLayout.Keys.Where(x => !Enum.IsDefined(x)).ToArray())
                ToolbarCommandsByLayout.Remove(layout);
        }
        public InkBackend InkBackend { get; set; } = InkBackend.Rime;
        public bool DeveloperModeEnabled { get; set; }
        public bool DeveloperNoticeSeen { get; set; }
        public bool ExitSeparatorEnabled { get; set; }
        public bool SeparateExitToolbarEnabled { get; set; }
        public void ResetPenDefaults()
        {
            PenColor = "red"; CustomPenArgb = null; PenThickness = 4;
            PenLineStyle = InkLineStyle.Solid; PenShape = InkShape.Freehand;
        }
        public string? CustomPenArgb { get; set; }
        public double EraserWidthDip { get; set; } = 56;
        public double EraserHeightDip { get; set; } = 72;
        // 保留旧宽高字段兼容已有设置；新版只调整整体高度，宽度按 SVG 比例联动。
        [System.Text.Json.Serialization.JsonIgnore]
        public double EraserSizeDip
        {
            get => EraserHeightDip;
            set { EraserHeightDip = value; EraserWidthDip = value * 56 / 72; }
        }
        public InkPageAnimationMode InkPageAnimation { get; set; } = InkPageAnimationMode.Replay;
        public int InkFadeDurationMs { get; set; } = 240;
        public int InkReplayDurationMs { get; set; } = 1000;
        public InkPageAnimationMode InkNextPageAnimation { get; set; } = InkPageAnimationMode.Retract;
        public int InkNextFadeDurationMs { get; set; } = 240;
        public int InkNextReplayDurationMs { get; set; } = 1000;
        public byte[] GetPenArgb()
        {
            if (PenColor == "custom" && CustomPenArgb is { Length: 8 } text)
                try { return Convert.FromHexString(text); } catch (FormatException) { }
            return (byte[])PenPalette.GetArgb(PenColor).Clone();
        }
        public void Validate()
        {
            if (!Enum.IsDefined(EntranceOrder)) EntranceOrder = ToolbarEntranceOrder.SidesFirst;
            NormalizeToolbarConfiguration();
            if (!Enum.IsDefined(PenLineStyle)) PenLineStyle = InkLineStyle.Solid;
            if (!Enum.IsDefined(PenShape)) PenShape = InkShape.Freehand;
            QuickLaunchEntries ??= new();
            var ids = new HashSet<string>();
            foreach (var entry in QuickLaunchEntries)
            {
                if (string.IsNullOrWhiteSpace(entry.Id) || !ids.Add(entry.Id)) { entry.Id = Guid.NewGuid().ToString("N"); ids.Add(entry.Id); }
                if (entry.PinnedLayout is { } position && !Enum.IsDefined(position)) entry.PinnedLayout = null;
            }
            if (DeveloperModeEnabled && (SeparateExitToolbarEnabled || ExitSeparatorEnabled))
            {
                foreach (var layout in Enum.GetValues<ToolbarLayout>())
                {
                    var order = GetToolbarItemOrder(layout).ToList();
                    int exit = order.IndexOf(CommandKey(ToolbarCommand.ExitShow));
                    if (exit < 0 || order.Count < 2) continue;
                    if (SeparateExitToolbarEnabled && exit + 1 < order.Count)
                        order.Insert(exit + 1, ToolbarLayoutItem.Create(true));
                    if (exit > 0) order.Insert(exit, ToolbarLayoutItem.Create(SeparateExitToolbarEnabled));
                    ToolbarItemOrderByLayout[layout] = order;
                    GetToolbarItemOrder(layout);
                }
            }
            ExitSeparatorEnabled = SeparateExitToolbarEnabled = false;
            if (!Enum.IsDefined(InkBackend)) InkBackend = InkBackend.Native;
            if (!Enum.IsDefined(InkPageAnimation) || InkPageAnimation == InkPageAnimationMode.Retract) InkPageAnimation = InkPageAnimationMode.Fade;
            InkFadeDurationMs = Math.Clamp(InkFadeDurationMs, 100, 1000);
            InkReplayDurationMs = Math.Clamp(InkReplayDurationMs, 300, 4000);
            if (!Enum.IsDefined(InkNextPageAnimation)) InkNextPageAnimation = InkPageAnimationMode.Fade;
            InkNextFadeDurationMs = Math.Clamp(InkNextFadeDurationMs, 100, 1000);
            InkNextReplayDurationMs = Math.Clamp(InkNextReplayDurationMs, 300, 4000);
            PenThickness = double.IsFinite(PenThickness) ? Math.Clamp(PenThickness, 2, 20) : 4;
            EraserWidthDip = double.IsFinite(EraserWidthDip) ? Math.Clamp(EraserWidthDip, 16, 160) : 56;
            EraserSizeDip = double.IsFinite(EraserHeightDip) ? Math.Clamp(EraserHeightDip, 24, 160) : 72;
            ToolbarBackgroundOpacity = Math.Clamp(ToolbarBackgroundOpacity, 0, 100);
            ToolbarMaterialIntensity = Math.Clamp(ToolbarMaterialIntensity, 0, 100);
            if (!Enum.IsDefined(ToolbarMaterial)) ToolbarMaterial = ToolbarMaterial.Solid;
            if (Theme is not ("auto" or "light" or "dark")) Theme = "auto";
        }
        public bool RunAtStartup { get; set; } = true;
        public List<string> StartupMigrationCompletedFor { get; set; } = new();
        public string StartupLastError { get; set; } = "";
        public bool AutoShowOverlay { get; set; } = true;

        // 工具条五区显示开关：默认保持历史行为（仅左右两条侧栏）。
        // 旧 JSON 缺字段时反序列化落到属性初始化器默认值，正好是期望行为，无需迁移
        public bool ShowLeftRail { get; set; } = true;
        public bool ShowRightRail { get; set; } = true;
        public bool ShowBottomLeft { get; set; } = true;
        public bool ShowBottomCenter { get; set; } = true;
        public bool ShowBottomRight { get; set; } = true;

        // 可空且无初始化值：JSON 缺该字段时保持 null（属性初始化器对"缺失字段"
        // 同样生效，不能用来表达默认），据此做一次性迁移
        private const int CurrentSettingsVersion = 6;
        public int? SettingsVersion { get; set; } = CurrentSettingsVersion;

        /// <summary>按固定顺序返回启用的工具条布局（真实放映 / 预览 / 重建共用）。</summary>
        public ToolbarLayout[] GetEnabledToolbarLayouts()
        {
            var layouts = new List<ToolbarLayout>();
            if (ShowLeftRail) { layouts.Add(ToolbarLayout.LeftRail); }
            if (ShowRightRail) { layouts.Add(ToolbarLayout.RightRail); }
            if (ShowBottomLeft) { layouts.Add(ToolbarLayout.BottomLeft); }
            if (ShowBottomCenter) { layouts.Add(ToolbarLayout.BottomCenter); }
            if (ShowBottomRight) { layouts.Add(ToolbarLayout.BottomRight); }
            return layouts.ToArray();
        }

        private static string FilePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RimePPT", "settings.json");

        public static AppSettings Load()
        {
            lock (Lock)
            {
                if (_instance is not null)
                {
                    return _instance;
                }

                try
                {
                    if (File.Exists(FilePath))
                    {
                        string json = File.ReadAllText(FilePath);
                        _instance = FromExistingJson(json);
                    }
                }
                catch
                {
                    // 损坏设置文件按默认处理
                }

                if (_instance is null)
                {
                    IsFreshInstallation = !File.Exists(FilePath);
                    _instance = new AppSettings();
                    _instance.ToolbarCommandsByLayout = Enum.GetValues<ToolbarLayout>()
                        .ToDictionary(x => x, ToolbarConfiguration.Defaults);
                }

                _instance.Validate();
                _instance.SettingsVersion = CurrentSettingsVersion;

                return _instance;
            }
        }

        public void Save()
        {
            Persist();
            NotifyChanged();
        }
        internal static AppSettings FromExistingJson(string json)
        {
            var settings = JsonSerializer.Deserialize<AppSettings>(json) ?? throw new JsonException("设置不能为空");
            using var document = JsonDocument.Parse(json);
            var existing = document.RootElement;
            if (!existing.TryGetProperty("RunAtStartup", out _)) settings.RunAtStartup = false;
            if (!existing.TryGetProperty("InkPageAnimation", out _)) settings.InkPageAnimation = InkPageAnimationMode.Fade;
            if (!existing.TryGetProperty("InkNextPageAnimation", out _)) settings.InkNextPageAnimation = settings.InkPageAnimation;
            if (!existing.TryGetProperty("InkNextFadeDurationMs", out _)) settings.InkNextFadeDurationMs = settings.InkFadeDurationMs;
            if (!existing.TryGetProperty("InkNextReplayDurationMs", out _)) settings.InkNextReplayDurationMs = settings.InkReplayDurationMs;
            if (!existing.TryGetProperty("ShowBottomLeft", out _)) settings.ShowBottomLeft = false;
            if (!existing.TryGetProperty("ShowBottomCenter", out _)) settings.ShowBottomCenter = false;
            if (!existing.TryGetProperty("ShowBottomRight", out _)) settings.ShowBottomRight = false;
            if (!existing.TryGetProperty("InkBackend", out _)) settings.InkBackend = InkBackend.Rime;
            if (settings.ToolbarCommandsByLayout is null)
                settings.ToolbarCommandsByLayout = Enum.GetValues<ToolbarLayout>().ToDictionary(x => x,
                    x => ToolbarConfiguration.Normalize(x, ToolbarConfiguration.LegacyCandidates(x).Where(settings.IsToolbarVisible)));
            settings.Validate();
            if (!existing.TryGetProperty(nameof(SettingsVersion), out _) || (settings.SettingsVersion ?? 0) < CurrentSettingsVersion)
            {
                foreach (var layout in Enum.GetValues<ToolbarLayout>())
                {
                    var commands = settings.GetToolbarCommands(layout);
                    if (!commands.Contains(ToolbarCommand.CollapseToolbar)) continue;
                    settings.SetToolbarCommands(layout, commands.Where(x => x != ToolbarCommand.CollapseToolbar));
                    settings.GetToolbarItemOrder(layout);
                }
                settings.SettingsVersion = CurrentSettingsVersion;
            }
            return settings;
        }

        public void NotifyChanged()
        {
            Validate();
            SettingsChanged?.Invoke(this, EventArgs.Empty);
        }

        internal void Persist()
        {
            Validate();
            lock (Lock)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                    File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
                }
                catch
                {
                }
            }

        }
    }
}
