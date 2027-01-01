using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using VeloTrans.App.Translation;
using VeloTrans.Core;
using VeloTrans.Core.Engines;
using Xunit;

namespace VeloTrans.Tests;

/// <summary>浮窗翻译会话的纯逻辑部分：防抖、请求抢占、语种切换与状态通知顺序。</summary>
public class AppViewModelTests
{
    private static readonly TimeSpan ShortDebounce = TimeSpan.FromMilliseconds(150);

    [Fact]
    public async Task Debounce_RapidInput_SendsOnlyTheFinalText()
    {
        TimeSpan debounce = TimeSpan.FromMilliseconds(400);
        await using var engine = new FakeEngine();
        await using var session = new TranslateSession(engine, debounce);

        for (int i = 1; i <= 5; i++)
        {
            session.SetText("text " + i);
            await Task.Delay(5);
        }

        Assert.True(await engine.WaitForRequestCountAsync(1), "防抖结束后应发起且仅发起 1 次请求");
        Assert.Equal("text 5", engine.Requests[0].SourceText);

        await Task.Delay(debounce + TimeSpan.FromMilliseconds(150));
        Assert.Single(engine.Requests);
    }

    [Fact]
    public async Task BlankText_NeverRequests_AndCancelsPendingDebounce()
    {
        await using var engine = new FakeEngine();
        await using var session = new TranslateSession(engine, ShortDebounce);
        var states = new ConcurrentQueue<TranslatePhase>();
        session.StateChanged += s => states.Enqueue(s.Phase);

        session.SetText("hello");
        session.SetText("   ");

        await Task.Delay(ShortDebounce + ShortDebounce);
        Assert.Empty(engine.Requests);
        Assert.Equal(TranslatePhase.Idle, states.Last());
    }

    [Fact]
    public async Task NewInput_CancelsInFlightStream()
    {
        await using var engine = new FakeEngine();
        var firstCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.Handler = (request, token) => request.SourceText == "first"
            ? AwaitCancellationAsync(token, firstCancelled)
            : YieldAsync("second done");

        await using var session = new TranslateSession(engine, TimeSpan.Zero);
        var outputLock = new object();
        var output = new StringBuilder();
        session.DeltaReceived += d =>
        {
            lock (outputLock)
            {
                output.Append(d);
            }
        };
        session.StateChanged += s =>
        {
            if (s.Phase == TranslatePhase.Completed)
            {
                secondCompleted.TrySetResult();
            }
        };

        session.SetText("first");
        Assert.True(await engine.WaitForRequestCountAsync(1));

        session.SetText("second");

        await firstCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(await engine.WaitForRequestCountAsync(2));
        await secondCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        string text;
        lock (outputLock)
        {
            text = output.ToString();
        }

        Assert.DoesNotContain("first", text);
        Assert.Equal("second done", text);
    }

    [Fact]
    public async Task Stream_AppendsDeltasAndReportsCompletedWithElapsed()
    {
        await using var engine = new FakeEngine();
        engine.Handler = (_, _) => YieldAsync("你", "好", "，", "世界");
        await using var session = new TranslateSession(engine, TimeSpan.Zero);

        var output = new StringBuilder();
        var phases = new ConcurrentQueue<TranslatePhase>();
        string? finalMessage = null;
        session.DeltaReceived += d => output.Append(d);
        session.StateChanged += s =>
        {
            phases.Enqueue(s.Phase);
            if (s.Phase == TranslatePhase.Completed)
            {
                finalMessage = s.Message;
            }
        };

        session.SetText("hello world");
        await WaitUntilAsync(() => Volatile.Read(ref finalMessage) is not null);

        Assert.Equal("你好，世界", output.ToString());
        Assert.Equal(new[] { TranslatePhase.Running, TranslatePhase.Completed }, phases.ToArray());
        Assert.StartsWith("完成 (", finalMessage);
        Assert.EndsWith("s)", finalMessage);
    }

    [Fact]
    public async Task RapidRetranslate_PreservesCausalOrder_RunningThenDeltasThenCompleted()
    {
        await using var engine = new FakeEngine();
        engine.Handler = (req, _) => req.SourceText == "first"
            ? YieldAsync("A", "B")
            : YieldAsync("X", "Y", "Z");

        await using var session = new TranslateSession(engine, TimeSpan.Zero);
        var events = new ConcurrentQueue<string>();
        var secondDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        session.StateChanged += s =>
        {
            events.Enqueue($"S:{s.Phase}");
            if (s.Phase == TranslatePhase.Completed && events.Count(e => e == "S:Running") >= 2)
            {
                secondDone.TrySetResult();
            }
        };
        session.DeltaReceived += d => events.Enqueue($"D:{d}");

        session.SetText("first");
        session.RetranslateNow();
        await secondDone.Task.WaitAsync(TimeSpan.FromSeconds(5));

        string[] seq = events.ToArray();
        int lastRunning = Array.LastIndexOf(seq, "S:Running");
        int lastCompleted = Array.LastIndexOf(seq, "S:Completed");
        Assert.True(lastRunning >= 0 && lastCompleted > lastRunning, $"顺序异常：{string.Join(",", seq)}");

        string[] afterLastRunning = seq[(lastRunning + 1)..lastCompleted];
        Assert.All(afterLastRunning, e => Assert.StartsWith("D:", e));
        Assert.True(afterLastRunning.Length >= 2);
    }

    [Fact]
    public async Task EngineFailure_ReportsFailedWithFirstLineOfMessage()
    {
        await using var engine = new FakeEngine();
        engine.Handler = (_, _) => throw new InvalidOperationException("模型文件缺失\nruntime/models/x.gguf");
        await using var session = new TranslateSession(engine, TimeSpan.Zero);

        TranslateSessionState? final = null;
        session.StateChanged += s => final = s;

        session.SetText("hello");
        await WaitUntilAsync(() => Volatile.Read(ref final) is { Phase: TranslatePhase.Failed });

        Assert.Equal(TranslatePhase.Failed, final!.Phase);
        Assert.Equal("模型文件缺失", final.Message);
    }

    [Fact]
    public async Task ExplicitSameSourceAndTarget_IsInvalidAndNeverRequests()
    {
        await using var engine = new FakeEngine();
        await using var session = new TranslateSession(engine, TimeSpan.Zero);
        var states = new ConcurrentQueue<TranslateSessionState>();
        session.StateChanged += s => states.Enqueue(s);

        session.SetLanguages(Language.English, Language.English);
        session.SetText("hello");

        await Task.Delay(100);
        Assert.Empty(engine.Requests);
        Assert.Equal(TranslatePhase.Invalid, states.Last().Phase);
    }

    [Fact]
    public async Task LanguageChange_RetranslatesImmediatelyWithNewTarget()
    {
        await using var engine = new FakeEngine();
        engine.Handler = (_, _) => YieldAsync("ok");
        await using var session = new TranslateSession(engine, TimeSpan.FromSeconds(5));
        session.StateChanged += _ => { };

        session.SetText("hello");
        await Task.Delay(50);
        Assert.Empty(engine.Requests); // 仍在 5 秒防抖内

        session.SetLanguages(Language.Auto, Language.Japanese);

        Assert.True(await engine.WaitForRequestCountAsync(1));
        TranslationRequest request = engine.Requests[0];
        Assert.Equal("hello", request.SourceText);
        Assert.Equal(Language.Auto, request.SourceLanguage);
        Assert.Equal(Language.Japanese, request.TargetLanguage);
    }

    [Fact]
    public async Task Cancel_DuringStream_SuppressesFurtherNotifications()
    {
        await using var engine = new FakeEngine();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.Handler = (_, token) => AwaitCancellationAsync(token, cancelled);
        await using var session = new TranslateSession(engine, TimeSpan.Zero);

        var phases = new ConcurrentQueue<TranslatePhase>();
        session.StateChanged += s => phases.Enqueue(s.Phase);

        session.SetText("hello");
        Assert.True(await engine.WaitForRequestCountAsync(1));
        session.Cancel();
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await Task.Delay(50);
        Assert.Equal(new[] { TranslatePhase.Running, TranslatePhase.Cancelled }, phases.ToArray());
    }

    // ------------------------------------------------------------------ 辅助

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "等待条件超时");
            await Task.Delay(10);
        }
    }

    private static async IAsyncEnumerable<string> YieldAsync(params string[] chunks)
    {
        foreach (string chunk in chunks)
        {
            await Task.Yield();
            yield return chunk;
        }
    }

    private static async IAsyncEnumerable<string> AwaitCancellationAsync(
        [EnumeratorCancellation] CancellationToken token,
        TaskCompletionSource signal)
    {
        await Task.Yield();
        try
        {
            await Task.Delay(Timeout.Infinite, token);
        }
        finally
        {
            signal.TrySetResult();
        }

        yield break;
    }

    private sealed class FakeEngine : ILlmEngine
    {
        private int _requestCount;

        public List<TranslationRequest> Requests { get; } = [];

        public Func<TranslationRequest, CancellationToken, IAsyncEnumerable<string>>? Handler { get; set; }

        public EngineStatusSnapshot CurrentStatus => EngineStatusSnapshot.Initial;

        public event EventHandler<EngineStatusSnapshot>? StatusChanged
        {
            add { }
            remove { }
        }

        public IAsyncEnumerable<string> TranslateStreamAsync(
            TranslationRequest request,
            CancellationToken cancellationToken = default)
        {
            lock (Requests)
            {
                Requests.Add(request);
            }

            Interlocked.Increment(ref _requestCount);
            return (Handler ?? ((_, _) => YieldAsync("ok")))(request, cancellationToken);
        }

        public Task ReleaseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetDeviceModeAsync(DeviceMode mode, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public async Task<bool> WaitForRequestCountAsync(int count)
        {
            DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (Volatile.Read(ref _requestCount) < count)
            {
                if (DateTime.UtcNow >= deadline)
                {
                    return false;
                }

                await Task.Delay(10);
            }

            return true;
        }
    }
}

public class OutsideClickDismissTests
{
    [Fact]
    public void OutsideClicks_FirstDoesNotClose_SecondClosesAndResets()
    {
        var tracker = new VeloTrans.App.OutsideClickDismissTracker(requiredOutsideClicks: 2);

        Assert.False(tracker.RecordMouseDown(isInsidePopup: false, isDropdownOpen: false, isPinned: false));
        Assert.Equal(1, tracker.OutsideClicks);

        Assert.True(tracker.RecordMouseDown(isInsidePopup: false, isDropdownOpen: false, isPinned: false));
        Assert.Equal(0, tracker.OutsideClicks);

        // 重置后需要再次点击两次才会关闭。
        Assert.False(tracker.RecordMouseDown(isInsidePopup: false, isDropdownOpen: false, isPinned: false));
        Assert.Equal(1, tracker.OutsideClicks);
    }

    [Fact]
    public void ClickInsidePopup_ResetsOutsideClickCount()
    {
        var tracker = new VeloTrans.App.OutsideClickDismissTracker(requiredOutsideClicks: 2);

        Assert.False(tracker.RecordMouseDown(isInsidePopup: false, isDropdownOpen: false, isPinned: false));
        Assert.Equal(1, tracker.OutsideClicks);

        Assert.False(tracker.RecordMouseDown(isInsidePopup: true, isDropdownOpen: false, isPinned: false));
        Assert.Equal(0, tracker.OutsideClicks);

        Assert.False(tracker.RecordMouseDown(isInsidePopup: false, isDropdownOpen: false, isPinned: false));
        Assert.Equal(1, tracker.OutsideClicks);
    }

    [Fact]
    public void PinnedOrDropdownOpen_NeverClosesOrIncrements()
    {
        var tracker = new VeloTrans.App.OutsideClickDismissTracker(requiredOutsideClicks: 2);

        Assert.False(tracker.RecordMouseDown(isInsidePopup: false, isDropdownOpen: false, isPinned: true));
        Assert.False(tracker.RecordMouseDown(isInsidePopup: false, isDropdownOpen: false, isPinned: true));
        Assert.Equal(0, tracker.OutsideClicks);

        Assert.False(tracker.RecordMouseDown(isInsidePopup: false, isDropdownOpen: true, isPinned: false));
        Assert.False(tracker.RecordMouseDown(isInsidePopup: false, isDropdownOpen: true, isPinned: false));
        Assert.Equal(0, tracker.OutsideClicks);
    }
}
