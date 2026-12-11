using System;
using System.Collections.Generic;
using System.Threading;
using Actuarius.Memory;
using Pontifex.RR;
using Pontifex.RR.Reliable;
using Pontifex.Utils;

namespace Pontifex.Tests.RR.RRUnreliableToRRReliable.Harness;

/// <summary>
/// Client request handler that records every ordered response and the terminal completion, and
/// releases every response payload.
/// </summary>
internal sealed class RecordingConverterClientHandler : RRRequestHandler, IRRReliableRequestHandler,
    IDisposable
{
    private readonly object _locker = new();
    private readonly List<int> _responses = new();
    private readonly List<RRReliableCompletionType> _finishes = new();

    public ManualResetEventSlim Finished { get; } = new(false);

    public int[] ResponseValues
    {
        get
        {
            lock (_locker)
            {
                return _responses.ToArray();
            }
        }
    }

    public RRReliableCompletionType[] Finishes
    {
        get
        {
            lock (_locker)
            {
                return _finishes.ToArray();
            }
        }
    }

    public bool WaitForFinish(TimeSpan timeout)
    {
        return Finished.Wait(timeout);
    }

    public void Response(UnionDataList response)
    {
        try
        {
            int value = response.Elements.Count > 0
                ? response.Elements[0].Alias.IntValue
                : int.MinValue;

            lock (_locker)
            {
                _responses.Add(value);
            }
        }
        finally
        {
            response.Release();
        }
    }

    public void Finish(RRReliableCompletionType type)
    {
        lock (_locker)
        {
            _finishes.Add(type);
        }

        Finished.Set();
    }

    public void Dispose()
    {
        Finished.Dispose();
    }
}

/// <summary>
/// Server handler that records every presented request and answers it later through the recorded
/// handle. It leaves every handle undecided so a test chooses responses, completion, or a stop.
/// </summary>
internal sealed class RecordingConverterServerHandler : IRRReliableServerHandler, IDisposable
{
    private readonly IMemoryRental _memory;
    private readonly object _locker = new();
    private readonly List<IRRReliableResponse> _handles = new();
    private int _lastRequestSize;

    public RecordingConverterServerHandler(IMemoryRental memory)
    {
        _memory = memory;
    }

    public ManualResetEventSlim Requested { get; } = new(false);

    public int LastRequestSize => Volatile.Read(ref _lastRequestSize);

    public SendResult Respond(int value)
    {
        return LatestHandle().Response(Payload(value));
    }

    public SendResult Complete()
    {
        return LatestHandle().Finish();
    }

    public void OnRequested(IEndPoint client, UnionDataList request, IRRReliableResponse response)
    {
        Volatile.Write(ref _lastRequestSize, request.GetDataSize());
        request.Release();

        lock (_locker)
        {
            _handles.Add(response);
        }

        Requested.Set();
    }

    private IRRReliableResponse LatestHandle()
    {
        lock (_locker)
        {
            if (_handles.Count == 0)
            {
                throw new InvalidOperationException("No request was presented to the server handler.");
            }

            return _handles[_handles.Count - 1];
        }
    }

    private UnionDataList Payload(int value)
    {
        UnionDataList payload = _memory.CollectablePool.Acquire<UnionDataList>();
        payload.PutLast(new UnionData(value));
        return payload;
    }

    public void Dispose()
    {
        Requested.Dispose();
    }
}
