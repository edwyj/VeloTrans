using System.Runtime.ExceptionServices;
using System.Windows.Input;
using VeloTrans.App;
using VeloTrans.App.Controls;
using VeloTrans.Core;
using VeloTrans.Core.Configuration;
using VeloTrans.Win32;
using Xunit;
using AppClass = VeloTrans.App.App;

namespace VeloTrans.Tests;

/// <summary>M2-2：快捷键格式化与录入、冲突检测、开机自启命令行、设置校验、热键绑定与设置窗加载。</summary>
public class SettingsAndStartupTests
{
    // ------------------------------------------------------------------ FormatHotkey

    [Theory]
    [InlineData(Key.D, ModifierKeys.Alt, "Alt+D")]
    [InlineData(Key.Space, ModifierKeys.Alt, "Alt+Space")]
    [InlineData(Key.S, ModifierKeys.Control | ModifierKeys.Alt, "Ctrl+Alt+S")]
    [InlineData(Key.Return, ModifierKeys.Control, "Ctrl+Enter")]
    [InlineData(Key.Tab, ModifierKeys.Control | ModifierKeys.Shift, "Ctrl+Shift+Tab")]
    [InlineData(Key.D3, ModifierKeys.Control, "Ctrl+3")]
    [InlineData(Key.F5, ModifierKeys.None, "F5")]
    [InlineData(Key.F12, ModifierKeys.None, "F12")]
    [InlineData(Key.K, ModifierKeys.Control | ModifierKeys.Shift | ModifierKeys.Windows | ModifierKeys.Alt, "Ctrl+Alt+Shift+Win+K")]
    public void FormatHotkey_ProducesCanonicalText_ThatTryParseAccepts(Key key, ModifierKeys modifiers, string expected)
    {
        string? text = HotkeyFormatter.FormatHotkey(key, modifiers);

        Assert.Equal(expected, text);
        Assert.True(GlobalHotkeyManager.TryParse(text!, out uint mods, out uint vk, out string? error), error ?? string.Empty);

        // 修饰键与主键都应原样还原（WPF 的 Key 枚举值与 Win32 虚拟键码不同，这里按 VK 换算）。
        Assert.Equal(modifiers, ToWpfModifiers(mods));
        uint expectedVk = key switch
        {
            >= Key.A and <= Key.Z => (uint)('A' + (key - Key.A)),
            >= Key.D0 and <= Key.D9 => (uint)('0' + (key - Key.D0)),
            >= Key.F1 and <= Key.F12 => 0x70 + (uint)(key - Key.F1),
            Key.Space => 0x20,
            Key.Return => 0x0D,
            Key.Tab => 0x09,
            _ => 0,
        };
        Assert.Equal(expectedVk, vk);
    }

    [Theory]
    [InlineData(Key.D, ModifierKeys.None)]                      // 普通键必须带修饰键
    [InlineData(Key.Space, ModifierKeys.None)]
    [InlineData(Key.LeftCtrl, ModifierKeys.Control)]             // 仅修饰键
    [InlineData(Key.LWin, ModifierKeys.Windows)]
    [InlineData(Key.OemTilde, ModifierKeys.Control)]             // 不支持的主键
    [InlineData(Key.Escape, ModifierKeys.Control)]
    [InlineData(Key.F13, ModifierKeys.None)]
    public void FormatHotkey_ReturnsNull_ForInvalidCombinations(Key key, ModifierKeys modifiers)
    {
        Assert.Null(HotkeyFormatter.FormatHotkey(key, modifiers));
    }

    [Fact]
    public void ModifierPreview_ShowsPressedModifiersInFixedOrder()
    {
        Assert.Null(HotkeyFormatter.FormatModifierPreview(ModifierKeys.None));
        Assert.Equal("Alt + …", HotkeyFormatter.FormatModifierPreview(ModifierKeys.Alt));
        Assert.Equal("Ctrl + Shift + …", HotkeyFormatter.FormatModifierPreview(ModifierKeys.Shift | ModifierKeys.Control));
    }

    // ------------------------------------------------------------------ HotkeyBox 录制逻辑

    [Fact]
    public void HotkeyBox_ModifierKeysPreview_InvalidKeyKeepsRecording_AltComboCommits()
    {
        RunInSta(() =>
        {
            var box = new HotkeyBox { Value = "Alt+D" };
            var states = new List<bool>();
            box.RecordingChanged += (_, recording) => states.Add(recording);

            // 只按修饰键：实时预览，不提交。
            box.BeginRecording();
            Assert.True(box.IsRecording);
            Assert.True(box.ProcessKey(Key.LeftCtrl, ModifierKeys.Control));
            Assert.Equal("Ctrl + …", box.Text);
            Assert.True(box.IsRecording);

            // 普通键缺少修饰键：提示并继续录制，原值不变。
            Assert.True(box.ProcessKey(Key.D, ModifierKeys.None));
            Assert.True(box.IsRecording);
            Assert.Equal(HotkeyBox.NeedModifierHint, box.Text);
            Assert.Equal("Alt+D", box.Value);

            // 录制前已提交的值在未预览修饰键时照常显示。
            box.ProcessKey(Key.LeftCtrl, ModifierKeys.Control | ModifierKeys.Alt);
            Assert.Equal("Ctrl + Alt + …", box.Text);

            // Alt 组合键：提交标准文本并结束录制。
            Assert.True(box.ProcessKey(Key.Space, ModifierKeys.Alt));
            Assert.Equal("Alt+Space", box.Value);
            Assert.False(box.IsRecording);
            Assert.Equal("Alt+Space", box.Text);
            Assert.Equal(new[] { true, false }, states);
            return 0;
        });
    }

    [Fact]
    public void HotkeyBox_BackspaceOrDelete_ClearsHotkey_MeaningDisabled()
    {
        RunInSta(() =>
        {
            var box = new HotkeyBox { Value = "Alt+D" };
            int commits = 0;
            box.ValueCommitted += _ => commits++;

            box.BeginRecording();
            Assert.True(box.ProcessKey(Key.Back, ModifierKeys.None));
            Assert.Equal(string.Empty, box.Value);
            Assert.False(box.IsRecording);
            Assert.Equal(HotkeyBox.DisabledHint, box.Text);

            // 空值上再次清空同样有效；带修饰键的 Backspace 不是清空，也不被当成合法主键。
            box.BeginRecording();
            Assert.True(box.ProcessKey(Key.Delete, ModifierKeys.None));
            Assert.Equal(string.Empty, box.Value);

            box.Value = "Ctrl+Alt+S";
            box.BeginRecording();
            Assert.True(box.ProcessKey(Key.Back, ModifierKeys.Alt));
            Assert.True(box.IsRecording);
            Assert.Equal("Ctrl+Alt+S", box.Value);
            Assert.Equal(2, commits);
            return 0;
        });
    }

    [Fact]
    public void HotkeyBox_Escape_RestoresValueFromBeforeRecording()
    {
        RunInSta(() =>
        {
            var box = new HotkeyBox { Value = "Alt+D" };
            int changes = 0;
            box.RecordingChanged += (_, _) => changes++;

            box.BeginRecording();
            Assert.True(box.ProcessKey(Key.S, ModifierKeys.Control | ModifierKeys.Alt));
            Assert.Equal("Ctrl+Alt+S", box.Value);

            // Esc 取消：恢复进入本次录制前的值。
            box.BeginRecording();
            Assert.True(box.ProcessKey(Key.Escape, ModifierKeys.None));
            Assert.Equal("Ctrl+Alt+S", box.Value);
            Assert.False(box.IsRecording);
            Assert.Equal("Ctrl+Alt+S", box.Text);
            Assert.Equal(4, changes);

            // 不在录制状态时不处理任何按键。
            Assert.False(box.ProcessKey(Key.Space, ModifierKeys.Alt));
            Assert.False(box.ProcessKey(Key.Escape, ModifierKeys.None));
            Assert.Equal("Ctrl+Alt+S", box.Value);

            // 失焦但未提交：同样回到进入录制前的值。
            box.BeginRecording();
            box.ProcessKey(Key.LeftCtrl, ModifierKeys.Control);
            box.EndRecording();
            box.EndRecording(); // 可重复调用
            Assert.False(box.IsRecording);
            Assert.Equal("Ctrl+Alt+S", box.Value);
            Assert.Equal("Ctrl+Alt+S", box.Text);
            Assert.Equal(6, changes);
            return 0;
        });
    }

    // ------------------------------------------------------------------ 冲突检测

    [Fact]
    public void FindDuplicates_ReportsLaterItem_WhenTwoHotkeysAreEquivalent()
    {
        (string, string, string?)[] items =
        [
            ("SelectionTranslate", "划词翻译", "Alt+D"),
            ("InputPopup", "输入弹窗", "alt+d"),
            ("ScreenshotOcr", "截图 OCR", "Alt+Space"),
        ];

        SettingsError error = Assert.Single(HotkeyRules.FindDuplicates(items));

        Assert.Equal("hotkey:InputPopup", error.Field);
        Assert.Contains("划词翻译", error.Message);
    }

    [Fact]
    public void FindDuplicates_AllowsMultipleEmptyHotkeys()
    {
        (string, string, string?)[] items =
        [
            ("SelectionTranslate", "划词翻译", null),
            ("InputPopup", "输入弹窗", ""),
            ("ScreenshotOcr", "截图 OCR", "   "),
        ];

        Assert.Empty(HotkeyRules.FindDuplicates(items));
        Assert.Empty(SettingsDraft.FromConfig(AppConfig.CreateDefault()).Validate());
    }

    [Fact]
    public void FindDuplicates_IgnoresDifferentHotkeys_AndEmptyOnes()
    {
        (string, string, string?)[] items =
        [
            ("A", "甲", "Ctrl+Alt+S"),
            ("B", "乙", "Ctrl+Alt+D"),
            ("C", "丙", ""),
            ("D", "丁", "F5"),
            ("E", "戊", null),
        ];

        Assert.Empty(HotkeyRules.FindDuplicates(items));
        Assert.False(HotkeyRules.AreEquivalent("Ctrl+Alt+S", "Ctrl+Shift+S"));
        Assert.False(HotkeyRules.AreEquivalent(null, null));
        Assert.True(HotkeyRules.AreEquivalent("Shift+Ctrl+F1", "Ctrl+Shift+F1"));
    }

    // ------------------------------------------------------------------ StartupManager

    [Theory]
    [InlineData(@"C:\App\VeloTrans.App.exe", @"C:\App\VeloTrans.App.exe")]
    [InlineData(@"C:\Program Files\VeloTrans\VeloTrans.App.exe", @"""C:\Program Files\VeloTrans\VeloTrans.App.exe""")]
    [InlineData(@"""C:\Program Files\VeloTrans\VeloTrans.App.exe""", @"""C:\Program Files\VeloTrans\VeloTrans.App.exe""")]
    [InlineData("  C:\\App\\VeloTrans.App.exe  ", @"C:\App\VeloTrans.App.exe")]
    public void BuildRunCommand_QuotesOnlyWhenNeeded_AndNeverTwice(string exePath, string expected)
    {
        Assert.Equal(expected, StartupManager.BuildRunCommand(exePath));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void BuildRunCommand_RejectsBlankPath(string? exePath)
    {
        Assert.ThrowsAny<ArgumentException>(() => StartupManager.BuildRunCommand(exePath!));
    }

    // ------------------------------------------------------------------ 设置校验

    [Fact]
    public void Validate_DefaultDraft_HasNoErrors()
    {
        Assert.Empty(SettingsDraft.FromConfig(AppConfig.CreateDefault()).Validate());
    }

    [Fact]
    public void AutoCheckUpdates_DefaultsFalse_AndRoundTripsThroughDraft()
    {
        AppConfig config = AppConfig.CreateDefault();
        Assert.False(config.Ui.AutoCheckUpdates);

        SettingsDraft draft = SettingsDraft.FromConfig(config);
        Assert.False(draft.AutoCheckUpdates);

        draft.AutoCheckUpdates = true;
        draft.ApplyTo(config);
        Assert.True(config.Ui.AutoCheckUpdates);
        Assert.True(SettingsDraft.FromConfig(config).AutoCheckUpdates);
    }

    [Theory]
    [InlineData(nameof(SettingsDraft.TtsSpeed), 1.5, null)]
    [InlineData(nameof(SettingsDraft.TtsSpeed), 0.5, null)]
    [InlineData(nameof(SettingsDraft.TtsSpeed), 2.0, null)]
    [InlineData(nameof(SettingsDraft.TtsSpeed), 0.49, "tts.Speed")]
    [InlineData(nameof(SettingsDraft.TtsSpeed), 2.01, "tts.Speed")]
    [InlineData(nameof(SettingsDraft.TtsVolume), 0.0, null)]
    [InlineData(nameof(SettingsDraft.TtsVolume), 0.65, null)]
    [InlineData(nameof(SettingsDraft.TtsVolume), 1.0, null)]
    [InlineData(nameof(SettingsDraft.TtsVolume), 1.5, null)]
    [InlineData(nameof(SettingsDraft.TtsVolume), 2.0, null)]
    [InlineData(nameof(SettingsDraft.TtsVolume), -0.01, "tts.Volume")]
    [InlineData(nameof(SettingsDraft.TtsVolume), 2.01, "tts.Volume")]
    [InlineData(nameof(SettingsDraft.MinFreeVramMb), 0, null)]
    [InlineData(nameof(SettingsDraft.MinFreeVramMb), -1, "llm.MinFreeVramMb")]
    [InlineData(nameof(SettingsDraft.YieldVramThresholdMb), -5, "llm.YieldVramThresholdMb")]
    [InlineData(nameof(SettingsDraft.IdleTimeoutSeconds), 0, null)]
    [InlineData(nameof(SettingsDraft.IdleTimeoutSeconds), 86400, null)]
    [InlineData(nameof(SettingsDraft.IdleTimeoutSeconds), 86401, "llm.IdleTimeoutSeconds")]
    [InlineData(nameof(SettingsDraft.TtsSpeakerId), -1, "tts.SpeakerId")]
    public void Validate_ChecksNumericBounds(string property, double value, string? expectedField)
    {
        SettingsDraft draft = SettingsDraft.FromConfig(AppConfig.CreateDefault());
        typeof(SettingsDraft).GetProperty(property)!.SetValue(draft, Convert.ChangeType(value, typeof(SettingsDraft).GetProperty(property)!.PropertyType));

        IReadOnlyList<SettingsError> errors = draft.Validate();

        if (expectedField is null)
        {
            Assert.Empty(errors);
        }
        else
        {
            SettingsError error = Assert.Single(errors);
            Assert.Equal(expectedField, error.Field);
        }
    }

    [Fact]
    public void Validate_ChecksTextFieldsAndReportsDuplicatesTogether()
    {
        var config = AppConfig.CreateDefault();
        var draft = new SettingsDraft
        {
            SelectionTranslate = "Alt+D",
            InputPopup = "Alt+D",
            ScreenshotOcr = "Hello",
            ServerPath = config.Llm.ServerPath,
            ModelPath = config.Llm.ModelPath,
            Theme = "Blue",
            TtsModelDir = "",
            OcrEngine = "Foo",
            OcrModelDir = " ",
        };

        List<SettingsError> errors = draft.Validate().ToList();

        Assert.Equal(
            new[]
            {
                // Validate 的上报顺序：先是无法解析的快捷键，再是重复的快捷键，然后按分组依次检查。
                "hotkey:ScreenshotOcr", "hotkey:InputPopup", "ui.Theme", "tts.ModelDir", "ocr.Engine", "ocr.ModelDir",
            },
            errors.Select(e => e.Field));
        Assert.Contains(errors, e => e.Field == "hotkey:InputPopup" && e.Message.Contains("划词翻译"));
    }

    [Fact]
    public void ApplyTo_WritesIntoExistingConfigInstances()
    {
        AppConfig config = AppConfig.CreateDefault();
        object llm = config.Llm;
        object ui = config.Ui;
        var draft = new SettingsDraft
        {
            SelectionTranslate = " Ctrl+Alt+K ",
            InputPopup = "",
            DeviceMode = DeviceMode.CpuOnly,
            MinFreeVramMb = 4096,
            YieldVramThresholdMb = 512,
            IdleTimeoutSeconds = 0,
            ServerPath = @" D:\llama\llama-server.exe ",
            ModelPath = "m.gguf",
            Theme = "dark",
            AlwaysOnTop = true,
            TtsModelDir = "tts",
            TtsSpeakerId = 3,
            TtsSpeed = 1.25,
            OcrEngine = "WindowsOcr",
            OcrModelDir = "ocr",
            OcrAutoMergeLines = false,
        };

        draft.ApplyTo(config);

        Assert.Same(llm, config.Llm); // 引擎持有同一引用，不能被替换
        Assert.Same(ui, config.Ui);
        Assert.Equal("Ctrl+Alt+K", config.Hotkeys.SelectionTranslate);
        Assert.Equal("", config.Hotkeys.InputPopup);
        Assert.Equal(DeviceMode.CpuOnly, config.Llm.DeviceMode);
        Assert.Equal(4096, config.Llm.MinFreeVramMb);
        Assert.Equal(512, config.Llm.YieldVramThresholdMb);
        Assert.Equal(0, config.Llm.IdleTimeoutSeconds);
        Assert.Equal(@"D:\llama\llama-server.exe", config.Llm.ServerPath);
        Assert.Equal("m.gguf", config.Llm.ModelPath);
        Assert.Equal("Dark", config.Ui.Theme);
        Assert.True(config.Ui.AlwaysOnTop);
        Assert.Equal(3, config.Tts.SpeakerId);
        Assert.Equal(1.25, config.Tts.Speed);
        Assert.Equal("WindowsOcr", config.Ocr.Engine);
        Assert.False(config.Ocr.AutoMergeLines);
        Assert.Empty(SettingsDraft.FromConfig(config).Validate());
    }

    [Theory]
    [InlineData("300", true, 300)]
    [InlineData(" 0 ", true, 0)]
    [InlineData("1,024", true, 1024)]
    [InlineData("2048.0", true, 2048)]
    [InlineData("abc", false, 0)]
    [InlineData("", false, 0)]
    [InlineData("1e", false, 0)]
    [InlineData(null, false, 0)]
    public void TryParseInt_AcceptsWholeNumbersOnly(string? text, bool expected, int value)
    {
        Assert.Equal(expected, SettingsDraft.TryParseInt(text, out int parsed));
        Assert.Equal(value, parsed);
    }

    [Theory]
    [InlineData("0.5", true, 0.5)]
    [InlineData("2", true, 2.0)]
    [InlineData("1.25x", false, 0)]
    public void TryParseDouble_ParsesUserInput(string? text, bool expected, double value)
    {
        Assert.Equal(expected, SettingsDraft.TryParseDouble(text, out double parsed));
        Assert.Equal(value, parsed);
    }

    // ------------------------------------------------------------------ HotkeyBinder

    [Fact]
    public void HotkeyBinder_Registers_Swaps_AndRollsBackOnFailure()
    {
        using var manager = new GlobalHotkeyManager();
        var binder = new HotkeyBinder(manager);
        Assert.True(manager.TryRegister("Occupied", "Ctrl+Alt+Shift+F10", () => { }, out string? _));

        const string F11 = "Ctrl+Alt+Shift+F11";
        const string F12 = "Ctrl+Alt+Shift+F12";

        // 正常注册两条；留空的 id 不注册。
        Assert.Empty(binder.Configure(
        [
            new HotkeyBinding("A", F11, () => { }),
            new HotkeyBinding("B", F12, () => { }),
            new HotkeyBinding("C", "", () => { }),
        ]));
        Assert.Equal(new Dictionary<string, string> { ["A"] = F11, ["B"] = F12 }, binder.ActiveHotkeys);

        // 交换两项热键：先全部注销再注册，不会与自己冲突。
        Assert.Empty(binder.Configure(
        [
            new HotkeyBinding("A", F12, () => { }),
            new HotkeyBinding("B", F11, () => { }),
        ]));
        Assert.Equal(F12, binder.ActiveHotkeys["A"]);
        Assert.Equal(F11, binder.ActiveHotkeys["B"]);

        // 一条格式错误：整体回滚到调用前的注册状态。
        IReadOnlyDictionary<string, string> errors = binder.Configure(
        [
            new HotkeyBinding("A", F11, () => { }),
            new HotkeyBinding("B", "NotAKey", () => { }),
        ]);
        Assert.Equal("B", Assert.Single(errors).Key);
        Assert.Equal(F12, binder.ActiveHotkeys["A"]);
        Assert.Equal(F11, binder.ActiveHotkeys["B"]);

        // 被其他注册占用的热键：报错并保留原注册。
        errors = binder.Configure([new HotkeyBinding("A", "Ctrl+Alt+Shift+F10", () => { })]);
        Assert.Equal("A", Assert.Single(errors).Key);
        Assert.Equal(F12, binder.ActiveHotkeys["A"]);

        // 录制期间暂停：全部注销；恢复后按期望配置重新注册。
        binder.SetPaused(true);
        binder.SetPaused(true);
        Assert.True(binder.IsPaused);
        Assert.Empty(binder.ActiveHotkeys);

        // 暂停期间的变更只记录，不注册。
        Assert.Empty(binder.Configure([new HotkeyBinding("A", F11, () => { })]));
        Assert.Empty(binder.ActiveHotkeys);

        binder.SetPaused(false);
        Assert.Equal(new Dictionary<string, string> { ["A"] = F11 }, binder.ActiveHotkeys);

        binder.Clear();
        Assert.Empty(binder.ActiveHotkeys);
    }

    // ------------------------------------------------------------------ 设置窗（真实加载 XAML）

    [Fact]
    public void SettingsWindow_LoadsFillsAndSwitchesTheme()
    {
        RunInSta(() =>
        {
            var app = new AppClass();
            app.InitializeComponent();
            try
            {
                using var theme = new ThemeManager("Dark");
                theme.Apply();
                Assert.Equal(AppTheme.Dark, theme.EffectiveTheme);

                var window = new SettingsWindow
                {
                    WindowStartupLocation = System.Windows.WindowStartupLocation.Manual,
                    Left = -30000,
                    Top = -30000,
                };
                window.LoadFrom(AppConfig.CreateDefault());
                Assert.False(window.IsRecordingHotkey);

                // 默认表单校验通过：Commit 收到草稿，保存成功后窗口关闭。
                SettingsDraft? committed = null;
                window.Commit = draft =>
                {
                    committed = draft;
                    return [];
                };
                window.Show();
                Assert.True(window.IsVisible);
                Assert.True(window.TrySave());
                Assert.NotNull(committed);
                Assert.Equal("Alt+D", committed!.SelectionTranslate);
                Assert.Equal("Alt+Space", committed.InputPopup);
                Assert.Equal("Alt+S", committed.ScreenshotOcr);
                Assert.False(window.IsVisible);

                // 表单校验失败（未暴露内部控件，这里只验证带错误返回的提交路径）。
                AppConfig config = AppConfig.CreateDefault();
                var reopened = new SettingsWindow
                {
                    WindowStartupLocation = System.Windows.WindowStartupLocation.Manual,
                    Left = -30000,
                    Top = -30000,
                    Commit = _ => [new SettingsError(HotkeyRules.HotkeyField("InputPopup"), "热键已被其他程序占用: Alt+Space")],
                };
                reopened.LoadFrom(config);
                reopened.Show();
                Assert.False(reopened.TrySave());
                Assert.True(reopened.IsVisible);
                reopened.Close();

                // 设置窗保存后的主题切换：实际主题不变时也应触发通知。
                int changes = 0;
                theme.ThemeChanged += () => changes++;
                Assert.True(theme.SetPreference("Light"));
                Assert.False(theme.SetPreference(" Light "));
                theme.Apply();
                Assert.Equal(AppTheme.Light, theme.EffectiveTheme);
                Assert.Equal(1, changes);

                ExerciseScrollingDropdownsAndRecording();
                return 0;
            }
            finally
            {
                // 不在这里泵消息循环：Shutdown 之后 Dispatcher 已进入关闭流程，PushFrame 会抛空引用。
                // 关闭回调排在该线程的队列里，随线程结束一并丢弃，不影响其他测试。
                app.Shutdown();
            }
        });
    }

    /// <summary>
    /// 每个进程只能创建一个 Application，所以与上一个测试共用：由它在同一个 STA 线程上调用（当前为浅色主题）。
    /// </summary>
    private static void ExerciseScrollingDropdownsAndRecording()
    {
        {

                var window = new SettingsWindow
                {
                    WindowStartupLocation = System.Windows.WindowStartupLocation.Manual,
                    Left = -30000,
                    Top = -30000,
                    Height = 360, // 小于内容高度：出现纵向滚动条
                };
                window.LoadFrom(AppConfig.CreateDefault());
                var recordings = new List<bool>();
                window.RecordingChanged += recording => recordings.Add(recording);
                window.Show();
                window.UpdateLayout();

                // 细滚动条模板已应用（内容超高时才实例化）；输入框内部的隐藏滚动条不算。
                System.Windows.Controls.Primitives.ScrollBar? scrollBar = FindVisuals<System.Windows.Controls.Primitives.ScrollBar>(window)
                    .FirstOrDefault(s => s.Visibility == System.Windows.Visibility.Visible);
                Assert.NotNull(scrollBar);
                Assert.True(scrollBar.ActualHeight > 0, $"内容超高时应显示纵向滚动条（窗口高 {window.ActualHeight}）");
                Assert.NotNull(scrollBar.Template.FindName("PART_Track", scrollBar));

                // 七个下拉框的弹出层模板都能展开（设备、主题、朗读引擎、中/英/日音色、OCR 引擎）。
                IReadOnlyList<System.Windows.Controls.ComboBox> boxes = FindVisuals<System.Windows.Controls.ComboBox>(window).ToList();
                Assert.Equal(7, boxes.Count);
                foreach (System.Windows.Controls.ComboBox box in boxes)
                {
                    box.IsDropDownOpen = true;
                    window.UpdateLayout();
                    Assert.True(box.IsDropDownOpen);
                    box.IsDropDownOpen = false;
                    window.UpdateLayout();
                }

                // 三个音色试听按钮在切换为“试听中…”后宽度稳定且不超出窗口右边界。
                foreach (string name in new[] { "PreviewChineseVoiceButton", "PreviewEnglishVoiceButton", "PreviewJapaneseVoiceButton" })
                {
                    var previewBtn = Assert.IsType<System.Windows.Controls.Button>(window.FindName(name));
                    previewBtn.Content = "试听中…";
                    window.UpdateLayout();
                    Assert.True(previewBtn.ActualWidth >= 64, $"{name} 宽度不足：{previewBtn.ActualWidth}");
                    System.Windows.Point topRight = previewBtn.TransformToAncestor(window)
                        .Transform(new System.Windows.Point(previewBtn.ActualWidth, 0));
                    Assert.True(topRight.X <= window.ActualWidth, $"{name} 超出窗口右边界：{topRight.X} > {window.ActualWidth}");
                    previewBtn.Content = "试听";
                }

                // 打开设置窗时焦点在页面本身，不会立刻进入录制。
                Assert.False(window.IsRecordingHotkey);
                Assert.Empty(recordings);

                // 快捷键框获得键盘焦点 → 通知外部暂停；失去焦点 → 通知恢复。
                window.Activate();
                IReadOnlyList<HotkeyBox> hotkeyBoxes = FindVisuals<HotkeyBox>(window).ToList();
                Assert.Equal(3, hotkeyBoxes.Count);
                HotkeyBox first = hotkeyBoxes[0];
                System.Windows.Input.Keyboard.Focus(first);
                Assert.True(first.IsRecording);
                Assert.True(window.IsRecordingHotkey);
                Assert.Equal(new[] { true }, recordings);

                System.Windows.Input.Keyboard.ClearFocus();
                Assert.False(first.IsRecording);
                Assert.False(window.IsRecordingHotkey);
                Assert.Equal(new[] { true, false }, recordings);
                Assert.Equal("Alt+D", first.Value);

                window.Close();
        }
    }

    // ------------------------------------------------------------------ 辅助

    private static IEnumerable<T> FindVisuals<T>(System.Windows.DependencyObject root) where T : System.Windows.DependencyObject
    {
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            System.Windows.DependencyObject child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T match)
            {
                yield return match;
            }

            foreach (T descendant in FindVisuals<T>(child))
            {
                yield return descendant;
            }
        }
    }

    private static ModifierKeys ToWpfModifiers(uint mods)
    {
        var result = ModifierKeys.None;
        if ((mods & 0x0002) != 0) result |= ModifierKeys.Control;
        if ((mods & 0x0001) != 0) result |= ModifierKeys.Alt;
        if ((mods & 0x0004) != 0) result |= ModifierKeys.Shift;
        if ((mods & 0x0008) != 0) result |= ModifierKeys.Windows;
        return result;
    }

    private static void RunInSta(Func<int> action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "STA 线程超时");
        if (error is not null)
        {
            ExceptionDispatchInfo.Capture(error).Throw();
        }
    }
}

public class SettingsDraftVoiceTests
{
    [Fact]
    public void Defaults_Validation_AndRoundTrip()
    {
        AppConfig config = AppConfig.CreateDefault();
        Assert.Equal("serena", config.Tts.ChineseVoice);
        Assert.Equal("aiden", config.Tts.EnglishVoice);
        Assert.Equal("ono_anna", config.Tts.JapaneseVoice);

        SettingsDraft draft = SettingsDraft.FromConfig(config);
        Assert.Equal("serena", draft.TtsChineseVoice);
        Assert.Equal("aiden", draft.TtsEnglishVoice);
        Assert.Equal("ono_anna", draft.TtsJapaneseVoice);
        Assert.Empty(draft.Validate());

        draft.TtsChineseVoice = "vivian";
        draft.TtsEnglishVoice = "ryan";
        draft.TtsJapaneseVoice = "sohee";
        Assert.Empty(draft.Validate());
        draft.ApplyTo(config);
        Assert.Equal("vivian", config.Tts.ChineseVoice);
        Assert.Equal("ryan", config.Tts.EnglishVoice);
        Assert.Equal("sohee", config.Tts.JapaneseVoice);

        draft.TtsChineseVoice = "invalid_voice";
        IReadOnlyList<SettingsError> errors = draft.Validate();
        Assert.Contains(errors, e => e.Field == "tts.ChineseVoice");

        draft.TtsChineseVoice = "serena";
        draft.TtsEngine = "Lightweight";
        Assert.Empty(draft.Validate());
        draft.ApplyTo(config);
        Assert.Equal("Lightweight", config.Tts.Engine);
        Assert.Equal("Lightweight", SettingsDraft.FromConfig(config).TtsEngine);

        draft.TtsEngine = "BadEngine";
        Assert.Contains(draft.Validate(), e => e.Field == "tts.Engine");
    }
}
