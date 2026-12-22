using LabelPrintCounter.Core.Engine;
using LabelPrintCounter.Core.Models;

namespace LabelPrintCounter.App.Services;

/// <summary>后台轮询循环。管理暂停、立即唤醒和异常隔离。</summary>
public sealed class MonitorHostService
{
    private readonly PrintMonitorService _monitor;
    private readonly Func<AppSettings> _settingsAccessor;
    private readonly FileLogger _logger;
    private readonly object _sleepGate = new();
    private CancellationTokenSource? _loopCts;
    private CancellationTokenSource? _sleepCts;
    private Task? _loopTask;
    private volatile bool _paused;

    public MonitorHostService(
        PrintMonitorService monitor,
        Func<AppSettings> settingsAccessor,
        FileLogger logger)
    {
        _monitor = monitor;
        _settingsAccessor = settingsAccessor;
        _logger = logger;
    }

    public bool IsPaused => _paused;
    public bool IsRunning => _loopTask is { IsCompleted: false };
    public string LastError { get; private set; } = string.Empty;

    public void Start()
    {
        if (_loopTask is not null)
        {
            return;
        }

        _loopCts = new CancellationTokenSource();
        _loopTask = Task.Run(() => LoopAsync(_loopCts.Token));
    }

    public void SetPaused(bool paused)
    {
        _paused = paused;
        if (!paused)
        {
            Wake();
        }
    }

    public void Wake()
    {
        lock (_sleepGate)
        {
            _sleepCts?.Cancel();
        }
    }

    public async Task StopAsync()
    {
        var loopCts = _loopCts;
        var loopTask = _loopTask;
        if (loopCts is null || loopTask is null)
        {
            return;
        }

        loopCts.Cancel();
        Wake();
        try
        {
            await loopTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.Error("停止监控循环时出错", ex);
        }
        finally
        {
            loopCts.Dispose();
            _loopCts = null;
            _loopTask = null;
        }
    }

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var cycleStartedAtMs = Environment.TickCount64;
            if (!_paused)
            {
                try
                {
                    await _monitor.RunCycleAsync(cancellationToken).ConfigureAwait(false);
                    LastError = string.Empty;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    LastError = ex.Message;
                    _logger.Error("监控轮询失败", ex);
                }
            }

            // 轮询间隔按“开始到开始”计算：扣除本轮采集耗时，避免打印机多时实际周期被拉长；
            // 留出至少 50ms 让出 CPU/磁盘，防止慢采集时连续满载。
            var configuredInterval = Math.Clamp(_settingsAccessor().PollIntervalMs, 100, 60_000);
            // 有活动任务时自适应加快轮询：WPS 一次打印多份时页数会在短时间内快速更新并在结束后立刻从队列消失；
            // 仅靠默认 200ms 间隔容易只采到初始 TotalPages=1（旧版曾出现 800 张只登记 1 张）。
            // 队列空闲时仍按用户配置的间隔，避免无谓占用 CPU。
            // v1.8.7：本地打印机的 15ms 峰值采样仍独立运行；主循环负责状态/模板/消失判定，
            // 80ms 足够捕获任务生命周期，同时比 60ms 再降约 25% 采集/CPU 开销。
            var targetInterval = _monitor.HasActiveJobs
                ? Math.Min(configuredInterval, 80)
                : configuredInterval;
            var elapsedMs = Environment.TickCount64 - cycleStartedAtMs;
            var delay = (int)Math.Clamp(targetInterval - elapsedMs, 50, 60_000);
            using var sleepCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            lock (_sleepGate)
            {
                _sleepCts = sleepCts;
            }

            try
            {
                await Task.Delay(delay, sleepCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // 设置已修改或用户要求立即轮询：马上开始下一轮。
            }
            catch (OperationCanceledException)
            {
                break;
            }
            finally
            {
                lock (_sleepGate)
                {
                    if (ReferenceEquals(_sleepCts, sleepCts))
                    {
                        _sleepCts = null;
                    }
                }
            }
        }
    }
}
