using System;
using System.Collections.Generic;
using System.Threading;
using Pontifex.RR;
using Pontifex.RR.Reliable;
using Pontifex.RR.Unreliable;
using Pontifex.Utils;

namespace Pontifex.Factory.Tests.RRConverter.Harness;

/// <summary>
/// Recording reliable client request handler. It owns and releases every response it receives.
/// </summary>
internal sealed class RecordingRRReliableRequestHandler : RRRequestHandler, IRRReliableRequestHandler
{
    private readonly object _sync = new();
    private readonly List<int> _responseSizes = new();
    private readonly List<RRReliableCompletionType> _finishes = new();
    private readonly ManualResetEventSlim _responseEvent = new(false);
    private readonly ManualResetEventSlim _finishEvent = new(false);

    public IReadOnlyList<int> ResponseSizes
    {
        get
        {
            lock (_sync)
            {
                return _responseSizes.ToArray();
            }
        }
    }

    public IReadOnlyList<RRReliableCompletionType> Finishes
    {
        get
        {
            lock (_sync)
            {
                return _finishes.ToArray();
            }
        }
    }

    public bool WaitForResponse(int milliseconds)
    {
        return _responseEvent.Wait(milliseconds);
    }

    public bool WaitForResponses(int count, int milliseconds)
    {
        lock (_sync)
        {
            while (_responseSizes.Count < count)
            {
                if (!Monitor.Wait(_sync, milliseconds))
                {
                    return false;
                }
            }

            return true;
        }
    }

    public bool WaitForFinish(int milliseconds)
    {
        return _finishEvent.Wait(milliseconds);
    }

    public void Response(UnionDataList response)
    {
        int size = response.GetDataSize();

        lock (_sync)
        {
            _responseSizes.Add(size);
            Monitor.PulseAll(_sync);
        }

        response.Release();
        _responseEvent.Set();
    }

    public void Finish(RRReliableCompletionType type)
    {
        lock (_sync)
        {
            _finishes.Add(type);
        }

        _finishEvent.Set();
    }
}

/// <summary>
/// Recording reliable server handler. It releases every request and rejects it unless configured to
/// leave it undecided.
/// </summary>
internal sealed class RecordingRRReliableServerHandler : IRRReliableServerHandler
{
    private readonly object _sync = new();
    private readonly List<int> _requestSizes = new();

    public bool RejectRequests { get; set; } = true;

    public int RequestCount { get; private set; }

    public IReadOnlyList<int> RequestSizes
    {
        get
        {
            lock (_sync)
            {
                return _requestSizes.ToArray();
            }
        }
    }

    public void OnRequested(IEndPoint client, UnionDataList request, IRRReliableResponse response)
    {
        int size = request.GetDataSize();
        request.Release();

        lock (_sync)
        {
            RequestCount++;
            _requestSizes.Add(size);
        }

        if (RejectRequests)
        {
            response.Reject();
        }
    }
}

/// <summary>
/// Recording unreliable request handler used by the scripted peer tests.
/// </summary>
internal sealed class RecordingRRUnreliableRequestHandler : RRRequestHandler,
    IRRUnreliableRequestHandler
{
    private readonly object _sync = new();
    private readonly List<int> _responseSizes = new();

    public IReadOnlyList<int> ResponseSizes
    {
        get
        {
            lock (_sync)
            {
                return _responseSizes.ToArray();
            }
        }
    }

    public void Response(UnionDataList response, int messageId, int messageCount)
    {
        int size = response.GetDataSize();

        lock (_sync)
        {
            _responseSizes.Add(size);
        }

        response.Release();
    }
}
