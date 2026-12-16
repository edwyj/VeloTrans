using System.Diagnostics;
using VeloTrans.Win32;

namespace VeloTrans.App;

/// <summary>一条热键的期望配置：<see cref="Hotkey"/> 为空表示禁用（不注册）。</summary>
public sealed record HotkeyBinding(string Id, string? Hotkey, Action Callback);

/// <summary>
/// 应用热键的统一入口：持有 <see cref="GlobalHotkeyManager"/>，负责「全部注销 → 逐一重新注册」、
/// 失败整体回滚，以及录制快捷键期间的暂停 / 恢复。设置窗保存时用它试探性重新注册。
/// </summary>
public sealed class HotkeyBinder
{
    private readonly GlobalHotkeyManager _manager;
    private readonly Dictionary<string, (string Hotkey, Action Callback)> _active = new(StringComparer.Ordinal);
    private Dictionary<string, (string Hotkey, Action Callback)> _desired = new(StringComparer.Ordinal);
    private bool _paused;

    public HotkeyBinder(GlobalHotkeyManager manager)
        => _manager = manager ?? throw new ArgumentNullException(nameof(manager));

    /// <summary>当前已成功注册的热键文本（id → 标准文本）；未注册或已禁用的 id 不在其中。</summary>
    public IReadOnlyDictionary<string, string> ActiveHotkeys
        => _active.ToDictionary(kv => kv.Key, kv => kv.Value.Hotkey, StringComparer.Ordinal);

    /// <summary>是否因录制快捷键而暂停（此时所有热键均已注销）。</summary>
    public bool IsPaused => _paused;

    /// <summary>重新注册期望热键时有条目失败（id + 原因）。暂停后恢复时的失败也经此上报。</summary>
    public event Action<string, string>? RegistrationFailed;

    /// <summary>
    /// 设置期望热键并立即注册（暂停期间只记录，恢复时再注册）。
    /// 任何一条注册失败都整体回滚到调用前的注册状态，并返回失败条目的原因（id → 错误）。
    /// </summary>
    public IReadOnlyDictionary<string, string> Configure(IEnumerable<HotkeyBinding> bindings)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        _desired = bindings.ToDictionary(
            b => b.Id,
            b => (b.Hotkey?.Trim() ?? string.Empty, b.Callback),
            StringComparer.Ordinal);

        if (_paused)
        {
            return new Dictionary<string, string>();
        }

        return Replace(_desired, rollbackOnFailure: true);
    }

    /// <summary>暂停（注销全部热键）或恢复（按期望配置重新注册）。可重复调用。</summary>
    public void SetPaused(bool paused)
    {
        if (paused == _paused)
        {
            return;
        }

        if (paused)
        {
            _paused = true;
            UnregisterAll();
            return;
        }

        _paused = false;
        Dictionary<string, string> errors = Replace(_desired, rollbackOnFailure: false);
        foreach (KeyValuePair<string, string> error in errors)
        {
            RegistrationFailed?.Invoke(error.Key, error.Value);
        }
    }

    /// <summary>注销当前全部热键（退出前调用）。</summary>
    public void Clear()
    {
        _desired = new Dictionary<string, (string Hotkey, Action Callback)>(StringComparer.Ordinal);
        if (!_paused)
        {
            UnregisterAll();
        }
    }

    /// <summary>
    /// 注销现有注册并注册 <paramref name="target"/>；有失败且 <paramref name="rollbackOnFailure"/> 时
    /// 恢复到调用前的注册状态（没有可回滚的旧注册时保留已成功的部分）。
    /// </summary>
    private Dictionary<string, string> Replace(
        Dictionary<string, (string Hotkey, Action Callback)> target,
        bool rollbackOnFailure)
    {
        // 交换两项热键等场景必须先全部注销，否则会与自己「冲突」。
        var previous = new Dictionary<string, (string Hotkey, Action Callback)>(_active, StringComparer.Ordinal);
        UnregisterAll();
        Dictionary<string, string> errors = Register(target);
        if (errors.Count > 0 && rollbackOnFailure && previous.Count > 0)
        {
            UnregisterAll();
            _ = Register(previous);
        }

        return errors;
    }

    private Dictionary<string, string> Register(Dictionary<string, (string Hotkey, Action Callback)> target)
    {
        Dictionary<string, string> errors = new(StringComparer.Ordinal);
        foreach (KeyValuePair<string, (string Hotkey, Action Callback)> item in target)
        {
            if (item.Value.Hotkey.Length == 0)
            {
                continue; // 留空 = 禁用
            }

            try
            {
                if (_manager.TryRegister(item.Key, item.Value.Hotkey, item.Value.Callback, out string? error))
                {
                    _active[item.Key] = item.Value;
                }
                else
                {
                    errors[item.Key] = error ?? "未知错误";
                }
            }
            catch (Exception ex)
            {
                errors[item.Key] = ex.Message;
            }
        }

        return errors;
    }

    private void UnregisterAll()
    {
        foreach (string id in _active.Keys)
        {
            try
            {
                _manager.Unregister(id);
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[VeloTrans] 注销热键 {id} 失败（忽略）：{ex.Message}");
            }
        }

        _active.Clear();
    }
}
