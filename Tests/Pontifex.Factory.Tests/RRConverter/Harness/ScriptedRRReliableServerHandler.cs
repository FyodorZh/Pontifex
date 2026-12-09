using System;
using System.Collections.Generic;
using System.Threading;
using Actuarius.Memory;
using Pontifex.RR.Reliable;
using Pontifex.Utils;

namespace Pontifex.Factory.Tests.RRConverter.Harness;

/// <summary>
/// A scripted reliable server application handler. It records every request, can answer
/// automatically, can hold the handles for explicit answers, and records every send result so the
/// tests can observe the bounded uplink queue.
/// </summary>
internal sealed class ScriptedRRReliableServerHandler : IRRReliableServerHandler
{
    private readonly object _sync = new object();
    private readonly IMemoryRental _memory;
    private readonly List<RequestRecord> _requests = new List<RequestRecord>();
    private readonly List<SendResult> _sendResults = new List<SendResult>();

    public ScriptedRRReliableServerHandler(IMemoryRental memory)
    {
        _memory = memory;
    }

    /// <summary>Answers every request immediately unless responses are held.</summary>
    public bool AutoRespond { get; set; } = true;

    /// <summary>Leaves the handles undecided until the test answers them.</summary>
    public bool HoldResponses { get; set; }

    /// <summary>Rejects every request instead of answering it.</summary>
    public bool AutoReject { get; set; }

    /// <summary>Answers with a payload as large as the request payload.</summary>
    public bool EchoRequestSize { get; set; } = true;

    /// <summary>The payload size used when <see cref="EchoRequestSize"/> is false.</summary>
    public int ResponsePayloadSize { get; set; } = 1;

    /// <summary>Finishes the request after the automatic response.</summary>
    public bool FinishAfterResponse { get; set; }

    public int RequestCount
    {
        get
        {
            lock (_sync)
            {
                return _requests.Count;
            }
        }
    }

    public IReadOnlyList<int> RequestSizes
    {
        get
        {
            lock (_sync)
            {
                var sizes = new int[_requests.Count];

                for (int i = 0; i < sizes.Length; i++)
                {
                    sizes[i] = _requests[i].Size;
                }

                return sizes;
            }
        }
    }

    public IReadOnlyList<IEndPoint> RequestSources
    {
        get
        {
            lock (_sync)
            {
                var sources = new IEndPoint[_requests.Count];

                for (int i = 0; i < sources.Length; i++)
                {
                    sources[i] = _requests[i].Source;
                }

                return sources;
            }
        }
    }

    public bool WaitForRequests(int count, int milliseconds)
    {
        lock (_sync)
        {
            while (_requests.Count < count)
            {
                if (!Monitor.Wait(_sync, milliseconds))
                {
                    return false;
                }
            }

            return true;
        }
    }

    public bool WaitForSentResponses(int count, int milliseconds)
    {
        lock (_sync)
        {
            while (_sendResults.Count < count)
            {
                if (!Monitor.Wait(_sync, milliseconds))
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>Answers the request at <paramref name="index"/> once.</summary>
    public SendResult Respond(int index)
    {
        return Respond(index, EchoRequestSize ? -1 : ResponsePayloadSize);
    }

    /// <summary>Answers the request at <paramref name="index"/> with the supplied payload size.</summary>
    public SendResult Respond(int index, int payloadSize)
    {
        RequestRecord record;

        lock (_sync)
        {
            record = _requests[index];
        }

        int size = payloadSize < 0 ? record.Size : payloadSize;
        UnionDataList frame = _memory.CollectablePool.Acquire<UnionDataList>();
        frame.PutLast(new UnionData(new MultiRefByteArray(new byte[size])));
        SendResult result = record.Response.Response(frame);

        if (result == SendResult.Ok && FinishAfterResponse)
        {
            result = record.Response.Finish();
        }

        lock (_sync)
        {
            _sendResults.Add(result);
            Monitor.PulseAll(_sync);
        }

        return result;
    }

    /// <summary>Completes the request at <paramref name="index"/> normally.</summary>
    public SendResult Finish(int index)
    {
        RequestRecord record;

        lock (_sync)
        {
            record = _requests[index];
        }

        SendResult result = record.Response.Finish();

        lock (_sync)
        {
            _sendResults.Add(result);
            Monitor.PulseAll(_sync);
        }

        return result;
    }

    /// <summary>Answers the request at <paramref name="index"/> the supplied number of times.</summary>
    public IReadOnlyList<SendResult> RespondMany(int index, int count, int payloadSize)
    {
        var results = new List<SendResult>(count);

        for (int i = 0; i < count; i++)
        {
            results.Add(Respond(index, payloadSize));
        }

        return results;
    }

    public void OnRequested(IEndPoint client, UnionDataList request, IRRReliableResponse response)
    {
        int size = request.GetDataSize();
        request.Release();
        int index;

        lock (_sync)
        {
            index = _requests.Count;
            _requests.Add(new RequestRecord(client, size, response));
            Monitor.PulseAll(_sync);
        }

        if (AutoReject)
        {
            response.Reject();
            return;
        }

        if (AutoRespond && !HoldResponses)
        {
            Respond(index);
        }
    }

    private readonly struct RequestRecord
    {
        public RequestRecord(IEndPoint source, int size, IRRReliableResponse response)
        {
            Source = source;
            Size = size;
            Response = response;
        }

        public IEndPoint Source { get; }

        public int Size { get; }

        public IRRReliableResponse Response { get; }
    }
}
