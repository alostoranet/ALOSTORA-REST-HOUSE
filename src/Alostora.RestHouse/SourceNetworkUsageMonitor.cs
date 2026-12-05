using System.Collections.Concurrent;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;

namespace Alostora.RestHouse;

/// <summary>
/// Counts inbound TCP/UDP payload bytes attributed by Windows kernel ETW to registered FFmpeg processes.
/// This is process-level received payload, not a wire-byte or ISP-billing counter.
/// </summary>
internal sealed class SourceNetworkUsageMonitor : IDisposable
{
    private readonly object _startGate = new();
    private readonly ConcurrentDictionary<int, Action<long>> _receivers = new();
    private TraceEventSession? _session;
    private Task? _processingTask;
    private string? _status;
    private bool _disposed;

    public bool IsAvailable => Volatile.Read(ref _session) is not null;
    public string Status => _status ?? "قياس بيانات الشبكة غير مهيأ.";

    public bool RegisterProcess(int processId, Action<long> addBytes)
    {
        if (_disposed || processId <= 0) return false;
        if (!EnsureStarted()) return false;
        _receivers[processId] = addBytes;
        return true;
    }

    public void UnregisterProcess(int processId)
    {
        if (processId > 0) _receivers.TryRemove(processId, out _);
    }

    private bool EnsureStarted()
    {
        if (IsAvailable) return true;
        lock (_startGate)
        {
            if (IsAvailable) return true;
            if (_disposed) return false;
            TraceEventSession? session = null;
            try
            {
                var name = "AlostoraNetworkUsage-" + Guid.NewGuid().ToString("N");
                session = new TraceEventSession(name, TraceEventSessionOptions.NoRestartOnCreate)
                {
                    StopOnDispose = true
                };

                session.Source.Kernel.TcpIpRecv += data => Add(data.ProcessID, data.size);
                session.Source.Kernel.TcpIpRecvIPV6 += data => Add(data.ProcessID, data.size);
                session.Source.Kernel.UdpIpRecv += data => Add(data.ProcessID, data.size);
                session.Source.Kernel.UdpIpRecvIPV6 += data => Add(data.ProcessID, data.size);
                session.EnableKernelProvider(KernelTraceEventParser.Keywords.NetworkTCPIP);

                _session = session;
                _status = "قياس بيانات الشبكة المستلمة من عمليات FFmpeg فعال.";
                _processingTask = Task.Factory.StartNew(
                    () =>
                    {
                        try { session.Source.Process(); }
                        catch (Exception ex) { _status = "توقف قياس الشبكة: " + ex.GetBaseException().Message; }
                        finally
                        {
                            Interlocked.CompareExchange(ref _session, null, session);
                        }
                    },
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default);
                return true;
            }
            catch (Exception ex)
            {
                try { session?.Dispose(); } catch { }
                _status = "قياس المصدر غير متاح: " + ex.GetBaseException().Message;
                return false;
            }
        }
    }

    private void Add(int processId, int size)
    {
        if (size <= 0 || !_receivers.TryGetValue(processId, out var receiver)) return;
        try { receiver(size); } catch { }
    }

    public void Dispose()
    {
        lock (_startGate)
        {
            if (_disposed) return;
            _disposed = true;
            _receivers.Clear();
            var session = _session;
            _session = null;
            try { session?.Dispose(); } catch { }
        }
    }
}
