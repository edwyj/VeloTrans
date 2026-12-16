using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using VeloTrans.Win32;
// 本项目同时启用了 WinForms（仅用于托盘图标），其全局 using 会带进同名类型，这里固定为 WPF 的。
using TextBox = System.Windows.Controls.TextBox;
using ToolTip = System.Windows.Controls.ToolTip;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using KeyboardFocusChangedEventArgs = System.Windows.Input.KeyboardFocusChangedEventArgs;
using Cursors = System.Windows.Input.Cursors;

namespace VeloTrans.App.Controls;

/// <summary>快捷键文本的格式化与识别（纯函数，便于单元测试）。</summary>
public static class HotkeyFormatter
{
    /// <summary>
    /// 把按键与修饰键格式化为标准热键字符串，顺序固定为 <c>Ctrl+Alt+Shift+Win+Key</c>（如 <c>Alt+D</c>、<c>Alt+Space</c>）。
    /// 仅修饰键、不受支持的主键、缺少修饰键的普通键返回 null；F1–F12 可单独使用。
    /// 结果一定能让 <see cref="GlobalHotkeyManager.TryParse"/> 解析。
    /// </summary>
    public static string? FormatHotkey(Key key, ModifierKeys modifiers)
    {
        string? name = KeyName(key);
        if (name is null)
        {
            return null;
        }

        bool hasModifier = (modifiers & ModifierKeys.Control) != 0
            || (modifiers & ModifierKeys.Alt) != 0
            || (modifiers & ModifierKeys.Shift) != 0
            || (modifiers & ModifierKeys.Windows) != 0;
        if (!hasModifier && !IsFunctionKey(key))
        {
            return null;
        }

        var text = new System.Text.StringBuilder();
        if ((modifiers & ModifierKeys.Control) != 0) text.Append("Ctrl+");
        if ((modifiers & ModifierKeys.Alt) != 0) text.Append("Alt+");
        if ((modifiers & ModifierKeys.Shift) != 0) text.Append("Shift+");
        if ((modifiers & ModifierKeys.Windows) != 0) text.Append("Win+");
        text.Append(name);

        string result = text.ToString();
        return GlobalHotkeyManager.TryParse(result, out _, out _, out _) ? result : null;
    }

    /// <summary>录制过程中只按下修饰键时的实时预览，如 <c>Ctrl + Alt + …</c>；没有任何修饰键返回 null。</summary>
    public static string? FormatModifierPreview(ModifierKeys modifiers)
    {
        if (modifiers == ModifierKeys.None)
        {
            return null;
        }

        var text = new System.Text.StringBuilder();
        if ((modifiers & ModifierKeys.Control) != 0) text.Append("Ctrl + ");
        if ((modifiers & ModifierKeys.Alt) != 0) text.Append("Alt + ");
        if ((modifiers & ModifierKeys.Shift) != 0) text.Append("Shift + ");
        if ((modifiers & ModifierKeys.Windows) != 0) text.Append("Win + ");
        return text.Length == 0 ? null : text.Append('…').ToString();
    }

    /// <summary>是否单独的修饰键（左右 Ctrl / Alt / Shift / Win）。</summary>
    public static bool IsModifierKey(Key key)
        => key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin;

    /// <summary>Alt 组合键在 WPF 中以 <see cref="Key.System"/> 上报，真实按键在 <see cref="KeyEventArgs.SystemKey"/>。</summary>
    public static Key ActualKey(KeyEventArgs e) => e.Key == Key.System ? e.SystemKey : e.Key;

    private static bool IsFunctionKey(Key key) => key >= Key.F1 && key <= Key.F12;

    private static string? KeyName(Key key) => key switch
    {
        >= Key.A and <= Key.Z => key.ToString(),
        >= Key.D0 and <= Key.D9 => ((int)key - (int)Key.D0).ToString(),
        >= Key.F1 and <= Key.F12 => key.ToString(),
        Key.Space => "Space",
        Key.Return => "Enter",
        Key.Tab => "Tab",
        _ => null,
    };
}

/// <summary>
/// 只读的快捷键录入框：获得键盘焦点即开始录制，Esc 取消，Backspace / Delete 清空（空字符串表示禁用该热键）。
/// 录制期间通过 <see cref="RecordingChanged"/> 通知外部暂停 / 恢复全局热键，避免把应用自己呼出来。
/// 逻辑集中在 <see cref="BeginRecording"/> / <see cref="ProcessKey"/>，不依赖真实键盘输入即可测试。
/// </summary>
public sealed class HotkeyBox : TextBox
{
    public const string RecordingHint = "请按下组合键… (Backspace 清空)";
    public const string DisabledHint = "未设置（已禁用）";
    public const string NeedModifierHint = "需要至少一个修饰键（F1–F12 可单独使用）";

    private string _value = string.Empty;
    private string _original = string.Empty;
    private string? _notice;
    private string? _preview;
    private bool _recording;
    private bool _finishing;

    /// <summary>已提交的快捷键（标准格式）；空字符串表示禁用。</summary>
    public string Value
    {
        get => _value;
        set
        {
            _value = value?.Trim() ?? string.Empty;
            if (_recording)
            {
                _original = _value;
            }
            RefreshDisplay();
        }
    }

    /// <summary>是否处于录制状态。</summary>
    public bool IsRecording => _recording;

    /// <summary>录制状态变化（参数为是否正在录制）。外部据此暂停 / 恢复全局热键。</summary>
    public event Action<HotkeyBox, bool>? RecordingChanged;

    /// <summary>快捷键被提交（含清空）后触发。</summary>
    public event Action<HotkeyBox>? ValueCommitted;

    public HotkeyBox()
    {
        IsReadOnly = true;
        IsReadOnlyCaretVisible = false;
        Cursor = Cursors.Hand;
        ToolTip = "点击后按下组合键；Backspace 清空表示禁用；Esc 取消本次编辑";
        Text = DisabledHint;
        RefreshDisplay();
    }

    /// <summary>进入录制状态（获得键盘焦点时调用；可重复调用）。</summary>
    public void BeginRecording()
    {
        if (_recording)
        {
            return;
        }

        _recording = true;
        _finishing = false;
        _original = _value;
        _notice = null;
        _preview = null;
        RefreshDisplay();
        RecordingChanged?.Invoke(this, true);
    }

    /// <summary>结束录制：未提交则恢复进入录制前的值（失去键盘焦点时调用；可重复调用）。</summary>
    public void EndRecording()
    {
        if (!_recording)
        {
            return;
        }

        bool committed = _finishing;
        _recording = false;
        _finishing = false;
        _notice = null;
        _preview = null;
        if (!committed)
        {
            _value = _original;
        }
        RefreshDisplay();
        RecordingChanged?.Invoke(this, false);
    }

    /// <summary>处理一次按键。返回是否已处理（true 表示不要再交给其他控件）。</summary>
    public bool ProcessKey(Key key, ModifierKeys modifiers)
    {
        if (!_recording || key == Key.ImeProcessed)
        {
            return false;
        }

        if (key == Key.Escape)
        {
            _finishing = true; // _value 仍是进入录制前的值（录制中不改 _value）
            _notice = null;
            _preview = null;
            Finish();
            return true;
        }

        if (key is Key.Back or Key.Delete && modifiers == ModifierKeys.None)
        {
            Commit(string.Empty);
            return true;
        }

        if (HotkeyFormatter.IsModifierKey(key))
        {
            _notice = null;
            _preview = HotkeyFormatter.FormatModifierPreview(modifiers);
            RefreshDisplay();
            return true;
        }

        string? formatted = HotkeyFormatter.FormatHotkey(key, modifiers);
        if (formatted is null)
        {
            _notice = NeedModifierHint;
            _preview = null;
            RefreshDisplay();
            return true;
        }

        Commit(formatted);
        return true;
    }


    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        BeginRecording();
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        EndRecording();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (ProcessKey(HotkeyFormatter.ActualKey(e), Keyboard.Modifiers))
        {
            e.Handled = true;
        }
    }

    protected override void OnPreviewKeyUp(KeyEventArgs e)
    {
        base.OnPreviewKeyUp(e);
        if (_recording && HotkeyFormatter.IsModifierKey(HotkeyFormatter.ActualKey(e)) && Keyboard.Modifiers == ModifierKeys.None)
        {
            _preview = null; // 修饰键全部抬起：撤掉实时预览
            RefreshDisplay();
        }
    }

    private void Commit(string value)
    {
        _value = value;
        _notice = null;
        _preview = null;
        _finishing = true;
        Finish();
        ValueCommitted?.Invoke(this);
    }

    private void Finish()
    {
        RefreshDisplay();
        if (IsKeyboardFocused)
        {
            // 把焦点交还给窗口：触发 LostKeyboardFocus → EndRecording → 外部恢复全局热键。
            Keyboard.ClearFocus();
        }
        else
        {
            EndRecording();
        }
    }

    private void RefreshDisplay()
    {
        string brushKey;
        string text;
        if (_recording && _notice is not null)
        {
            brushKey = "WarnBrush";
            text = _notice;
        }
        else
        {
            bool muted;
            if (_recording)
            {
                text = _preview ?? _value;
                muted = _preview is null;
            }
            else
            {
                text = _value.Length == 0 ? DisabledHint : _value;
                muted = _value.Length == 0;
            }

            if (text.Length == 0)
            {
                text = RecordingHint;
                muted = true;
            }

            brushKey = muted ? "MutedBrush" : "TextBrush";
        }

        Text = text;
        // 用资源引用而不是画刷实例：主题切换后自动跟随，不会停留在旧色板。
        SetResourceReference(TextElement.ForegroundProperty, brushKey);
    }
}
