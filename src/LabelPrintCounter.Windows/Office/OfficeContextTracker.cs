namespace LabelPrintCounter.Windows.Office;

/// <summary>
/// 后台轮询 Excel/WPS 活动工作表，保留最近几分钟的上下文采样。
/// 独立 STA 线程执行 COM 调用，不阻塞 UI 或监控循环；COM 卡住时只会暂停采样，不影响登记。
/// </summary>
public sealed class OfficeContextTracker : IDisposable
{
    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan DefaultRetention = TimeSpan.FromMinutes(5);

    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _retention;
    private readonly object _gate = new();
    private readonly List<OfficeContextSnapshot> _snapshots = new();
    private readonly ManualResetEventSlim _stop = new(false);
    private Thread? _thread;
    private bool _started;
    private bool _disposed;
    private DateTime? _lastAttemptAtUtc;
    private DateTime? _lastCaptureAtUtc;
    private string _lastError = string.Empty;

    public OfficeContextTracker(TimeSpan? pollInterval = null, TimeSpan? retention = null)
    {
        _pollInterval = pollInterval ?? DefaultPollInterval;
        _retention = retention ?? DefaultRetention;
        if (_pollInterval < TimeSpan.FromMilliseconds(100))
        {
            _pollInterval = TimeSpan.FromMilliseconds(100);
        }

        if (_retention < TimeSpan.FromSeconds(10))
        {
            _retention = TimeSpan.FromSeconds(10);
        }
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_started || _disposed)
            {
                return;
            }

            _started = true;
            _thread = new Thread(PollLoop)
            {
                IsBackground = true,
                Name = "LabelPrintCounter.OfficeContext",
            };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
        }
    }

    public IReadOnlyList<OfficeContextSnapshot> GetSnapshots()
    {
        lock (_gate)
        {
            return _snapshots.OrderBy(s => s.ObservedAtUtc).ToArray();
        }
    }

    /// <summary>
    /// 记录由 WPS 加载项桥接上报的活动工作簿/工作表；与 COM 采样共用同一份历史，
    /// 供模板匹配按任务时间选择最近的上下文。可由任意线程调用。
    /// </summary>
    public void RecordExternalContext(OfficeContextSnapshot snapshot)
    {
        if (snapshot is null
            || string.IsNullOrWhiteSpace(snapshot.WorkbookName)
            || string.IsNullOrWhiteSpace(snapshot.ActiveSheetName))
        {
            return;
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _snapshots.Add(snapshot);
            if (_lastCaptureAtUtc is null || snapshot.ObservedAtUtc > _lastCaptureAtUtc.Value)
            {
                _lastCaptureAtUtc = snapshot.ObservedAtUtc;
            }

            var cutoff = snapshot.ObservedAtUtc - _retention;
            _snapshots.RemoveAll(s => s.ObservedAtUtc < cutoff);
        }
    }

    public OfficeContextStatus GetStatus()
    {
        lock (_gate)
        {
            var recent = _snapshots
                .OrderByDescending(s => s.ObservedAtUtc)
                .Take(20)
                .OrderBy(s => s.ObservedAtUtc)
                .ToArray();
            return new OfficeContextStatus(_lastAttemptAtUtc, _lastCaptureAtUtc, _lastError, recent);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _stop.Set();
        }

        var thread = _thread;
        if (thread is not null && thread != Thread.CurrentThread)
        {
            try
            {
                thread.Join(TimeSpan.FromMilliseconds(1500));
            }
            catch
            {
            }
        }

        _thread = null;
    }

    private void PollLoop()
    {
        while (!_stop.IsSet)
        {
            var attemptAt = DateTime.UtcNow;
            try
            {
                var contexts = OfficeComContextReader.ReadActiveContexts(attemptAt);
                lock (_gate)
                {
                    _lastAttemptAtUtc = attemptAt;
                    if (contexts.Count > 0)
                    {
                        _snapshots.AddRange(contexts);
                        _lastCaptureAtUtc = attemptAt;
                        _lastError = string.Empty;
                    }

                    var cutoff = attemptAt - _retention;
                    _snapshots.RemoveAll(snapshot => snapshot.ObservedAtUtc < cutoff);
                }
            }
            catch (Exception ex)
            {
                lock (_gate)
                {
                    _lastAttemptAtUtc = attemptAt;
                    _lastError = ex.Message;
                }
            }

            if (_stop.Wait(_pollInterval))
            {
                break;
            }
        }
    }
}
