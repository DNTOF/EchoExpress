// Copyright (C) 2026 DNT_OF
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Threading;
using System.Threading.Tasks;

namespace EchoExpress.Services;

/// <summary>
/// 录音目录总大小配额监控服务（彻底解耦 SLDataAPI.Plugin / WsControlService，支持独立运行与可测实例化）。
/// </summary>
public sealed class RecordingUsageService
{
    private readonly object _stateLock = new object();
    private readonly object _scanLock = new object();
    private readonly RecordingUsageTracker _tracker = new RecordingUsageTracker();

    private Func<string>? _dirProvider;
    private Func<long>? _thresholdProvider;
    private Action<RecordingUsageStatus, RecordingUsageTransition>? _onTransition;
    private volatile RecordingUsageStatus? _latest;
    private volatile bool _running;
    private int _generation;
    private int _workerActive;
    private int _rescanPending;

    public RecordingUsageStatus? Latest => _latest;
    public bool IsRunning => _running;

    /// <summary>是否已有扫描在排队或正在后台执行。供桥接在尚无缓存时避免重复派发初扫。</summary>
    public bool HasPendingOrActiveScan =>
        Volatile.Read(ref _workerActive) != 0 || Volatile.Read(ref _rescanPending) != 0;

    /// <summary>每次扫描完成后触发（含 None / Exceeded / Recovered），供 SLDataAPI 桥接同步缓存与状态跃迁推送。</summary>
    public event Action<RecordingUsageStatus, RecordingUsageTransition>? ScanCompleted;

    public void Init(
        Func<string> dirProvider,
        Func<long> thresholdProvider,
        Action<RecordingUsageStatus, RecordingUsageTransition>? onTransition = null,
        bool scheduleInitialScan = true)
    {
        if (dirProvider == null) throw new ArgumentNullException(nameof(dirProvider));
        if (thresholdProvider == null) throw new ArgumentNullException(nameof(thresholdProvider));

        lock (_stateLock)
        {
            _dirProvider = dirProvider;
            _thresholdProvider = thresholdProvider;
            _onTransition = onTransition;
            _generation++;
            _running = true;
            _latest = null;
            _tracker.Reset();
            Interlocked.Exchange(ref _rescanPending, 0);
        }

        if (scheduleInitialScan)
            ScheduleScan();
    }

    public void Stop()
    {
        lock (_stateLock)
        {
            _generation++;
            _running = false;
            _latest = null;
            _tracker.Reset();
            Interlocked.Exchange(ref _rescanPending, 0);
        }
    }

    public RecordingUsageStatus? GetLatestOrScan()
    {
        RecordingUsageStatus? cur = _latest;
        if (cur != null)
            return cur;
        return ScanNow(notifyIfChanged: true);
    }

    public void ScheduleScan()
    {
        if (!_running)
            return;

        Interlocked.Exchange(ref _rescanPending, 1);
        if (Interlocked.CompareExchange(ref _workerActive, 1, 0) != 0)
            return;

        try
        {
            Task.Run(() =>
            {
                try
                {
                    while (_running && Interlocked.Exchange(ref _rescanPending, 0) == 1)
                    {
                        try
                        {
                            ScanNow(notifyIfChanged: true);
                        }
                        catch (Exception ex)
                        {
                            VoiceLog.Debug($"[EchoExpress] 录音目录总大小扫描异常（忽略）: {ex.Message}");
                        }
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref _workerActive, 0);
                    if (_running && Volatile.Read(ref _rescanPending) == 1)
                        ScheduleScan();
                }
            });
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _workerActive, 0);
            VoiceLog.Debug($"[EchoExpress] 派发录音目录大小异步扫描异常（忽略）: {ex.Message}");
        }
    }

    public RecordingUsageStatus? ScanNow(bool notifyIfChanged = true)
    {
        Func<string>? dirProvider;
        Func<long>? thresholdProvider;
        Action<RecordingUsageStatus, RecordingUsageTransition>? onTransition;
        int scanGeneration;

        lock (_stateLock)
        {
            if (!_running)
                return null;
            dirProvider = _dirProvider;
            thresholdProvider = _thresholdProvider;
            onTransition = _onTransition;
            scanGeneration = _generation;
        }

        string dir = dirProvider?.Invoke() ?? "";
        long threshold = thresholdProvider?.Invoke() ?? RecordingUsagePolicy.DefaultWarnTotalBytes;

        RecordingUsageStatus status;
        RecordingUsageTransition transition;

        lock (_scanLock)
        {
            RecordingUsageMeasurement measurement = RecordingUsagePolicy.ScanDirectory(dir);
            lock (_stateLock)
            {
                if (!_running || _generation != scanGeneration)
                    return null;
                transition = _tracker.Update(measurement, threshold, out status);
                _latest = status;
            }
        }

        if (transition == RecordingUsageTransition.Exceeded)
        {
            VoiceLog.Warn(
                $"[EchoExpress] 录音目录总大小已达到告警阈值：{RecordingUsagePolicy.FormatBytes(status.TotalBytes)} / " +
                $"{RecordingUsagePolicy.FormatBytes(status.WarnTotalBytes)}（共 {status.FileCount} 个文件，目录：{dir}）");

            if (notifyIfChanged)
                InvokeCallbackSafe(onTransition, status, transition);
        }
        else if (transition == RecordingUsageTransition.Recovered)
        {
            if (status.WarnTotalBytes <= 0L)
            {
                VoiceLog.Info(
                    $"[EchoExpress] 录音目录总大小告警已关闭（当前占用 {RecordingUsagePolicy.FormatBytes(status.TotalBytes)}，共 {status.FileCount} 个文件）。");
            }
            else
            {
                VoiceLog.Info(
                    $"[EchoExpress] 录音目录总大小已回落至告警阈值以下：{RecordingUsagePolicy.FormatBytes(status.TotalBytes)} / " +
                    $"{RecordingUsagePolicy.FormatBytes(status.WarnTotalBytes)}（共 {status.FileCount} 个文件）。");
            }

            if (notifyIfChanged)
                InvokeCallbackSafe(onTransition, status, transition);
        }

        InvokeScanCompletedSafe(status, notifyIfChanged ? transition : RecordingUsageTransition.None);

        return status;
    }

    private void InvokeScanCompletedSafe(RecordingUsageStatus status, RecordingUsageTransition transition)
    {
        Action<RecordingUsageStatus, RecordingUsageTransition>? handlers = ScanCompleted;
        if (handlers == null)
            return;

        foreach (Delegate d in handlers.GetInvocationList())
        {
            try { ((Action<RecordingUsageStatus, RecordingUsageTransition>)d)(status, transition); }
            catch (Exception ex)
            {
                VoiceLog.Debug($"[EchoExpress] 录音占用扫描完成回调异常（忽略）: {ex.Message}");
            }
        }
    }

    private static void InvokeCallbackSafe(
        Action<RecordingUsageStatus, RecordingUsageTransition>? callback,
        RecordingUsageStatus status,
        RecordingUsageTransition transition)
    {
        if (callback == null)
            return;
        try { callback(status, transition); }
        catch (Exception ex)
        {
            VoiceLog.Debug($"[EchoExpress] 配额状态跃迁回调异常（忽略）: {ex.Message}");
        }
    }
}
