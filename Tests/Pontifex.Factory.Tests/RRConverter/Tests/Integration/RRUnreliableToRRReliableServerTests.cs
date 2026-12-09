using System;
using System.Collections.Generic;
using System.Text;
using Actuarius.Memory;
using NUnit.Framework;
using Pontifex.Converters;
using Pontifex.Factory.Tests.RRConverter.Harness;
using Pontifex.RR;
using Pontifex.RR.Reliable;
using Pontifex.RR.Unreliable;
using Pontifex.StopReasons;
using Pontifex.Utils;
using Scriba;

namespace Pontifex.Factory.Tests.RRConverter.Integration;

[TestFixture]
[Category("Factory.RRConverter")]
[Category("Factory.RRConverter.Integration")]
public sealed class RRUnreliableToRRReliableServerTests
{
    private const int DefaultRequestTtlMilliseconds = 1000;
    private const int DefaultResponseTtlMilliseconds = 5000;

    [Test]
    public void Lifecycle_WhenStartedAndStopped_RunsWithoutCallbacksBeforeStart()
    {
        using var scenario = new Scenario();
        ScriptedConverterClient client = scenario.NewClient();
        client.SendHandshake(scenario.Server.MessageMaxByteSize,
            DefaultRequestTtlMilliseconds);

        Assert.That(scenario.Handler.RequestCount, Is.Zero,
            "the inner transport is not registered before the server starts");

        scenario.Start();

        Assert.That(scenario.Server.IsStarted, Is.True);
        Assert.That(scenario.Server.Stop(), Is.True);
        Assert.That(scenario.StopCount, Is.EqualTo(1));
        Assert.That(scenario.Stopped[0], Is.Not.Null);
        Assert.That(scenario.Handler.RequestCount, Is.Zero);
    }

    [Test]
    public void Start_WhenInnerStartFails_ReturnsFalseWithoutCallbacks()
    {
        using var scenario = new Scenario();
        scenario.Network.FailNextServerStart = true;

        Assert.That(scenario.TryStart(), Is.False);
        Assert.That(scenario.Server.IsValid, Is.False);
        Assert.That(scenario.StopCount, Is.Zero);
        Assert.That(scenario.Handler.RequestCount, Is.Zero);
    }

    [Test]
    public void Handshake_WhenVersionMismatch_RejectsAndCreatesNoSession()
    {
        using var scenario = new Scenario();
        scenario.Start();
        ScriptedConverterClient client = scenario.NewClient();

        client.SendHandshake((short)(RRConverterProtocol.Version + 1),
            RRConverterProtocol.Name, scenario.Server.MessageMaxByteSize,
            DefaultRequestTtlMilliseconds);
        scenario.Server.PumpForTests();

        Assert.That(client.WaitForControlResponses(1, 2000), Is.True);
        Assert.That(client.ControlResponses[0].Kind,
            Is.EqualTo(RRConverterControlKind.HandshakeReject));
        Assert.That(client.ControlResponses[0].Text, Is.EqualTo("version mismatch"));
        Assert.That(scenario.Server.SessionCountForTests, Is.Zero);
    }

    [Test]
    public void Handshake_WhenNameMismatch_RejectsAndCreatesNoSession()
    {
        using var scenario = new Scenario();
        scenario.Start();
        ScriptedConverterClient client = scenario.NewClient();

        client.SendHandshake(RRConverterProtocol.Version, "foreign-converter",
            scenario.Server.MessageMaxByteSize, DefaultRequestTtlMilliseconds);
        scenario.Server.PumpForTests();

        Assert.That(client.WaitForControlResponses(1, 2000), Is.True);
        Assert.That(client.ControlResponses[0].Kind,
            Is.EqualTo(RRConverterControlKind.HandshakeReject));
        Assert.That(client.ControlResponses[0].Text, Is.EqualTo("name mismatch"));
        Assert.That(scenario.Server.SessionCountForTests, Is.Zero);
    }

    [Test]
    public void Handshake_WhenCapacityMismatch_RejectsAndCreatesNoSession()
    {
        using var scenario = new Scenario();
        scenario.Start();
        ScriptedConverterClient client = scenario.NewClient();

        client.SendHandshake(scenario.Server.MessageMaxByteSize - 1,
            DefaultRequestTtlMilliseconds);
        scenario.Server.PumpForTests();

        Assert.That(client.WaitForControlResponses(1, 2000), Is.True);
        Assert.That(client.ControlResponses[0].Kind,
            Is.EqualTo(RRConverterControlKind.HandshakeReject));
        Assert.That(client.ControlResponses[0].Text, Is.EqualTo("capacity mismatch"));
        Assert.That(scenario.Server.SessionCountForTests, Is.Zero);
    }

    [Test]
    public void Handshake_WhenRequestTtlIsInvalid_RejectsAndCreatesNoSession()
    {
        using var scenario = new Scenario();
        scenario.Start();
        ScriptedConverterClient client = scenario.NewClient();

        client.SendHandshake(scenario.Server.MessageMaxByteSize, 0);
        scenario.Server.PumpForTests();

        Assert.That(client.WaitForControlResponses(1, 2000), Is.True);
        Assert.That(client.ControlResponses[0].Kind,
            Is.EqualTo(RRConverterControlKind.HandshakeReject));
        Assert.That(client.ControlResponses[0].Text, Is.EqualTo("invalid request ttl"));
        Assert.That(scenario.Server.SessionCountForTests, Is.Zero);
    }

    [Test]
    public void Handshake_WhenControlPayloadIsMalformed_RejectsAndCreatesNoSession()
    {
        using var scenario = new Scenario();
        scenario.Start();
        ScriptedConverterClient client = scenario.NewClient();

        UnionDataList frame = scenario.ClientMemory.CollectablePool.Acquire<UnionDataList>();
        frame.PutLast(new UnionData(RRConverterProtocol.Version));
        frame.PutLast(new UnionData(
            new MultiRefByteArray(Encoding.UTF8.GetBytes(RRConverterProtocol.Name))));
        frame.PutLast(new UnionData((byte)RRConverterControlKind.HandshakeRequest));
        frame.PutLast(new UnionData(scenario.Server.MessageMaxByteSize));
        client.SendRawFrame(frame);

        scenario.Server.PumpForTests();

        Assert.That(client.WaitForControlResponses(1, 2000), Is.True);
        Assert.That(client.ControlResponses[0].Kind,
            Is.EqualTo(RRConverterControlKind.HandshakeReject));
        Assert.That(client.ControlResponses[0].Text, Is.EqualTo("invalid request ttl"));
        Assert.That(scenario.Server.SessionCountForTests, Is.Zero);
    }

    [Test]
    public void Poll_WithoutSession_IsRejectedWithoutCreatingOne()
    {
        using var scenario = new Scenario();
        scenario.Start();
        ScriptedConverterClient client = scenario.NewClient();

        client.SendPoll();
        scenario.Server.PumpForTests();

        Assert.That(scenario.Server.SessionCountForTests, Is.Zero);
        Assert.That(client.TotalResponseMessages, Is.Zero);
    }

    [Test]
    public void Data_WithoutSession_IsRejectedWithoutCreatingOne()
    {
        using var scenario = new Scenario();
        scenario.Start();
        ScriptedConverterClient client = scenario.NewClient();

        client.SendOuterRequest(1, 8);
        scenario.Server.PumpForTests();

        Assert.That(scenario.Server.SessionCountForTests, Is.Zero);
        Assert.That(scenario.Handler.RequestCount, Is.Zero);
        Assert.That(client.TotalResponseMessages, Is.Zero);
    }

    [Test]
    public void Control_WhenPrefixIsMalformed_IsReleasedWithoutCreatingASession()
    {
        using var scenario = new Scenario();
        scenario.Start();
        ScriptedConverterClient client = scenario.NewClient();

        UnionDataList frame = scenario.ClientMemory.CollectablePool.Acquire<UnionDataList>();
        frame.PutLast(new UnionData(0));
        client.SendRawFrame(frame);

        scenario.Server.PumpForTests();

        Assert.That(scenario.Server.SessionCountForTests, Is.Zero);
        Assert.That(client.TotalResponseMessages, Is.Zero);
        Assert.That(scenario.WrapperMemory.Live, Is.Zero,
            "the malformed control request is released");
        Assert.That(scenario.WrapperMemory.Errors, Is.Zero);
    }

    [Test]
    public void Handshake_WhenSentBeforePump_IsOnlyEnqueued()
    {
        using var scenario = new Scenario();
        scenario.Start();
        ScriptedConverterClient client = scenario.NewClient();

        client.SendHandshake(scenario.Server.MessageMaxByteSize,
            DefaultRequestTtlMilliseconds);

        Assert.That(scenario.Server.SessionCountForTests, Is.Zero,
            "OnRequested only enqueues; the pump creates the session");
        Assert.That(client.TotalResponseMessages, Is.Zero);

        scenario.Server.PumpForTests();

        Assert.That(client.WaitForControlResponses(1, 2000), Is.True);
        Assert.That(scenario.Server.SessionCountForTests, Is.EqualTo(1));
    }

    [Test]
    public void PendingHandshake_WhenStopped_IsReleasedAndClosed()
    {
        using var scenario = new Scenario();
        scenario.Start();
        ScriptedConverterClient client = scenario.NewClient();

        client.SendHandshake(scenario.Server.MessageMaxByteSize,
            DefaultRequestTtlMilliseconds);

        scenario.Server.Stop();
        scenario.Server.PumpForTests();

        Assert.That(client.TotalResponseMessages, Is.Zero,
            "the pending handshake is never answered");
        Assert.That(scenario.WrapperMemory.Live, Is.Zero,
            "the pending request is released and its handle is closed");
        Assert.That(scenario.WrapperMemory.Errors, Is.Zero);
    }

    [Test]
    public void Handshake_WhenRepeatedForLiveSession_IsAcceptedWithoutReplacingIt()
    {
        using var scenario = new Scenario();
        scenario.Start();
        ScriptedConverterClient client = scenario.NewClient();

        scenario.Handshake(client);
        Assert.That(scenario.Server.SessionCountForTests, Is.EqualTo(1));

        client.SendHandshake(scenario.Server.MessageMaxByteSize,
            DefaultRequestTtlMilliseconds);
        scenario.Server.PumpForTests();

        Assert.That(client.WaitForControlResponses(2, 2000), Is.True);
        Assert.That(client.ControlResponses[1].Kind,
            Is.EqualTo(RRConverterControlKind.HandshakeAccepted));
        Assert.That(client.ControlResponses[1].OuterMax,
            Is.EqualTo(scenario.Server.MessageMaxByteSize));
        Assert.That(scenario.Server.SessionCountForTests, Is.EqualTo(1));

        scenario.Handler.HoldResponses = true;
        client.SendOuterRequest(1, 8);
        scenario.Server.PumpForTests();
        Assert.That(scenario.Handler.WaitForRequests(1, 2000), Is.True);
        Assert.That(scenario.Handler.Respond(0, 10), Is.EqualTo(SendResult.Ok));
        scenario.Server.PumpForTests();

        client.SendPoll();
        scenario.Server.PumpForTests();
        client.PumpAndSend();

        Assert.That(client.WaitForUserFrames(1, 2000), Is.True,
            "the existing session still carries a request after the repeated handshake");
    }

    [Test]
    public void Downlink_WhenTwoResponsesAreQueued_BatchesThemInOrder()
    {
        using var scenario = new Scenario();
        scenario.Start();
        scenario.Handler.HoldResponses = true;
        ScriptedConverterClient client = scenario.NewClient();
        scenario.Handshake(client);

        client.SendOuterRequest(1, 10);
        client.SendOuterRequest(2, 20);
        scenario.Server.PumpForTests();

        Assert.That(scenario.Handler.WaitForRequests(2, 2000), Is.True);

        Assert.That(scenario.Handler.Respond(0, 10), Is.EqualTo(SendResult.Ok));
        Assert.That(scenario.Handler.Respond(1, 20), Is.EqualTo(SendResult.Ok));
        Assert.That(scenario.Handler.WaitForSentResponses(2, 2000), Is.True);

        scenario.Server.PumpForTests();

        ScriptedConverterClient.SegmentHandler poll = client.SendPoll();
        scenario.Server.PumpForTests();
        client.PumpAndSend();

        Assert.That(client.WaitForUserFrames(2, 2000), Is.True);
        Assert.That(poll.IsComplete, Is.True);
        Assert.That(poll.LastMessageCount, Is.EqualTo(2));

        IReadOnlyList<ScriptedConverterClient.ReceivedUserFrame> frames = client.UserFrames;
        Assert.That(frames[0].Header.FrameType, Is.EqualTo(RRReliableFrameType.Response));
        Assert.That(frames[0].Header.RequestId, Is.EqualTo((ushort)1));
        Assert.That(frames[0].Header.Ordinal, Is.EqualTo(1u));
        Assert.That(frames[1].Header.RequestId, Is.EqualTo((ushort)2));
        Assert.That(frames[1].Header.Ordinal, Is.EqualTo(1u));
    }

    [Test]
    public void Data_WhenPollIsHeld_IsAnsweredOnItsOwnHandle()
    {
        using var scenario = new Scenario();
        scenario.Start();
        scenario.Handler.HoldResponses = true;
        ScriptedConverterClient client = scenario.NewClient();
        scenario.Handshake(client);

        ScriptedConverterClient.SegmentHandler poll = client.SendPoll();
        scenario.Server.PumpForTests();
        Assert.That(poll.ReceivedMessageCount, Is.Zero, "the poll is held");

        client.SendOuterRequest(1, 8);
        scenario.Server.PumpForTests();

        ScriptedConverterClient.SegmentHandler data = LastSegment(client);
        Assert.That(data.ReceivedMessageCount, Is.EqualTo(1),
            "the data segment is answered on its own handle");
        Assert.That(poll.ReceivedMessageCount, Is.Zero,
            "the held poll is not preferred over the data segment");
        Assert.That(scenario.Handler.WaitForRequests(1, 2000), Is.True);
    }

    [Test]
    public void Data_WhenSeveralSegmentsAreDrained_AreAnsweredInFifoOrder()
    {
        using var scenario = new Scenario();
        scenario.Start();
        scenario.Handler.HoldResponses = true;
        ScriptedConverterClient client = scenario.NewClient();
        scenario.Handshake(client);

        client.SendOuterRequest(1, 4);
        client.SendOuterRequest(2, 4);
        client.SendOuterRequest(3, 4);

        scenario.Server.PumpForTests();

        Assert.That(client.ResponseOrder, Is.EqualTo(new[] { 1, 2, 3 }));

        foreach (ScriptedConverterClient.SegmentHandler segment in client.Segments)
        {
            if (segment.Index != 0)
            {
                Assert.That(segment.ReceivedMessageCount, Is.EqualTo(1),
                    "every data handle is answered in the same drain");
            }
        }

        Assert.That(scenario.Handler.WaitForRequests(3, 2000), Is.True);
    }

    [Test]
    public void Downlink_WhenHandleExpires_KeepsPacketsQueued()
    {
        using var scenario = new Scenario();
        scenario.Start();
        scenario.Handler.HoldResponses = true;
        ScriptedConverterClient client = scenario.NewClient();
        scenario.Handshake(client);

        client.SendOuterRequest(1, 8);
        scenario.Server.PumpForTests();
        Assert.That(scenario.Handler.WaitForRequests(1, 2000), Is.True);
        Assert.That(scenario.Handler.Respond(0, 10), Is.EqualTo(SendResult.Ok));
        scenario.Server.PumpForTests();

        client.SendOuterRequest(2, 8);
        scenario.Network.Advance(DefaultResponseTtlMilliseconds + 1);
        scenario.Server.PumpForTests();

        Assert.That(client.UserFrames, Is.Empty,
            "the expired data handle is abandoned and keeps the queued packets");

        ScriptedConverterClient.SegmentHandler poll = client.SendPoll();
        scenario.Server.PumpForTests();
        client.PumpAndSend();

        Assert.That(client.WaitForUserFrames(1, 2000), Is.True,
            "a later segment delivers the preserved packet");
        Assert.That(poll.IsComplete, Is.True);
    }

    [Test]
    public void Data_WhenPacketIsDuplicated_ProducesOneOuterRequest()
    {
        using var scenario = new Scenario();
        scenario.Start();
        scenario.Handler.HoldResponses = true;
        ScriptedConverterClient client = scenario.NewClient();
        scenario.Handshake(client);

        scenario.Network.DuplicateNextClientToServer();
        client.SendOuterRequest(1, 8);
        scenario.Server.PumpForTests();

        Assert.That(scenario.Handler.WaitForRequests(1, 2000), Is.True);
        Assert.That(scenario.Handler.RequestCount, Is.EqualTo(1));
    }

    [Test]
    public void Sessions_WhenTwoClientsAreActive_KeepIndependentState()
    {
        using var scenario = new Scenario();
        scenario.Start();
        scenario.Handler.HoldResponses = true;
        ScriptedConverterClient first = scenario.NewClient("converter-server-client-a");
        ScriptedConverterClient second = scenario.NewClient("converter-server-client-b");
        scenario.Handshake(first);
        scenario.Handshake(second);
        Assert.That(scenario.Server.SessionCountForTests, Is.EqualTo(2));

        first.SendOuterRequest(1, 10);
        second.SendOuterRequest(2, 20);
        scenario.Server.PumpForTests();

        Assert.That(scenario.Handler.WaitForRequests(2, 2000), Is.True);
        Assert.That(scenario.Handler.RequestSources, Has.Count.EqualTo(2));

        Assert.That(scenario.Handler.Respond(0, 10), Is.EqualTo(SendResult.Ok));
        Assert.That(scenario.Handler.Respond(1, 20), Is.EqualTo(SendResult.Ok));
        scenario.Server.PumpForTests();

        first.SendPoll();
        second.SendPoll();
        scenario.Server.PumpForTests();
        first.PumpAndSend();
        second.PumpAndSend();

        Assert.That(first.WaitForUserFrames(1, 2000), Is.True);
        Assert.That(second.WaitForUserFrames(1, 2000), Is.True);
        Assert.That(first.UserFrames[0].Header.RequestId, Is.EqualTo((ushort)1));
        Assert.That(second.UserFrames[0].Header.RequestId, Is.EqualTo((ushort)2));
    }

    [Test]
    public void Poll_WhenDataAppears_IsAnsweredAsynchronously()
    {
        using var scenario = new Scenario();
        scenario.Start();
        scenario.Handler.HoldResponses = true;
        ScriptedConverterClient client = scenario.NewClient();
        scenario.Handshake(client);

        client.SendOuterRequest(1, 8);
        scenario.Server.PumpForTests();
        Assert.That(scenario.Handler.WaitForRequests(1, 2000), Is.True);

        ScriptedConverterClient.SegmentHandler poll = client.SendPoll();
        scenario.Server.PumpForTests();
        Assert.That(poll.ReceivedMessageCount, Is.Zero, "the poll is held");

        Assert.That(scenario.Handler.Respond(0, 10), Is.EqualTo(SendResult.Ok));
        scenario.Server.PumpForTests();

        Assert.That(poll.ReceivedMessageCount, Is.EqualTo(1),
            "the held poll is answered without a new client segment");

        client.PumpAndSend();
        Assert.That(client.WaitForUserFrames(1, 2000), Is.True);
    }

    [Test]
    public void Poll_WhenHoldExpires_SendsKeepaliveAndPreservesTheOutbox()
    {
        using var scenario = new Scenario();
        scenario.Start();
        scenario.Handler.HoldResponses = true;
        ScriptedConverterClient client = scenario.NewClient();
        scenario.Handshake(client);

        ScriptedConverterClient.SegmentHandler poll = client.SendPoll();
        scenario.Server.PumpForTests();
        Assert.That(poll.ReceivedMessageCount, Is.Zero);

        scenario.Network.Advance(scenario.HoldMilliseconds + 1);
        scenario.Server.PumpForTests();

        Assert.That(poll.ReceivedMessageCount, Is.EqualTo(1));
        Assert.That(client.WaitForControlResponses(2, 2000), Is.True);
        Assert.That(client.ControlResponses[0].Kind,
            Is.EqualTo(RRConverterControlKind.HandshakeAccepted));
        Assert.That(client.ControlResponses[1].Kind, Is.EqualTo(RRConverterControlKind.Poll));

        client.SendOuterRequest(1, 8);
        scenario.Server.PumpForTests();
        Assert.That(scenario.Handler.WaitForRequests(1, 2000), Is.True);
        Assert.That(scenario.Handler.Respond(0, 10), Is.EqualTo(SendResult.Ok));
        scenario.Server.PumpForTests();

        client.SendPoll();
        scenario.Server.PumpForTests();
        client.PumpAndSend();

        Assert.That(client.WaitForUserFrames(1, 2000), Is.True,
            "the outbox is preserved across the hold expiry");
    }

    [Test]
    public void Poll_WhenSecondArrives_ReplacesTheFirstWithoutLeakingIt()
    {
        using var scenario = new Scenario();
        scenario.Start();
        scenario.Handler.HoldResponses = true;
        ScriptedConverterClient client = scenario.NewClient();
        scenario.Handshake(client);

        ScriptedConverterClient.SegmentHandler firstPoll = client.SendPoll();
        scenario.Server.PumpForTests();
        Assert.That(firstPoll.ReceivedMessageCount, Is.Zero);

        ScriptedConverterClient.SegmentHandler secondPoll = client.SendPoll();
        scenario.Server.PumpForTests();

        Assert.That(firstPoll.ReceivedMessageCount, Is.EqualTo(1),
            "the old poll is answered with a keepalive");
        Assert.That(client.WaitForControlResponses(2, 2000), Is.True);
        Assert.That(client.ControlResponses[1].Kind, Is.EqualTo(RRConverterControlKind.Poll));
        Assert.That(secondPoll.ReceivedMessageCount, Is.Zero);

        client.SendOuterRequest(1, 8);
        scenario.Server.PumpForTests();
        Assert.That(scenario.Handler.WaitForRequests(1, 2000), Is.True);
        Assert.That(scenario.Handler.Respond(0, 10), Is.EqualTo(SendResult.Ok));
        scenario.Server.PumpForTests();

        Assert.That(secondPoll.ReceivedMessageCount, Is.EqualTo(1),
            "the replacement poll receives the next batch");
        client.PumpAndSend();
        Assert.That(client.WaitForUserFrames(1, 2000), Is.True);
    }

    [Test]
    public void Reaping_WhenSessionIsIdle_ClosesItAndAllowsAFreshHandshake()
    {
        // The response TTL is longer than the idle timeout, so the live outer handle survives
        // until OnSessionClosed closes it.
        using var scenario = new Scenario(responseTtlMs: 120000);
        scenario.Start();
        scenario.Handler.HoldResponses = true;
        ScriptedConverterClient client = scenario.NewClient("converter-reaped-client");
        scenario.Handshake(client);

        client.SendOuterRequest(1, 8);
        scenario.Server.PumpForTests();
        Assert.That(scenario.Handler.WaitForRequests(1, 2000), Is.True);

        scenario.Network.Advance(RRConverterProtocol.SessionIdleTimeoutMilliseconds);
        scenario.Server.PumpForTests();

        Assert.That(scenario.Server.SessionCountForTests, Is.Zero);
        Assert.That(scenario.Handler.Respond(0, 4), Is.EqualTo(SendResult.Error),
            "reaping closes the outer response handle");

        client.SendPoll();
        scenario.Server.PumpForTests();
        Assert.That(scenario.Server.SessionCountForTests, Is.Zero,
            "a poll after reaping does not create a session");

        client.Dispose();
        ScriptedConverterClient fresh = scenario.NewClient("converter-reaped-client");
        scenario.Handshake(fresh);
        Assert.That(scenario.Server.SessionCountForTests, Is.EqualTo(1));

        fresh.SendOuterRequest(2, 8);
        scenario.Server.PumpForTests();
        Assert.That(scenario.Handler.WaitForRequests(2, 2000), Is.True);
        Assert.That(scenario.Handler.Respond(1, 10), Is.EqualTo(SendResult.Ok));
        scenario.Server.PumpForTests();

        fresh.SendPoll();
        scenario.Server.PumpForTests();
        fresh.PumpAndSend();
        Assert.That(fresh.WaitForUserFrames(1, 2000), Is.True);
    }

    [Test]
    public void LinkFailure_WhenOneSessionFails_ClosesOnlyThatSession()
    {
        using var scenario = new Scenario();
        scenario.Start();
        scenario.Handler.HoldResponses = true;
        ScriptedConverterClient failing = scenario.NewClient("converter-failing-client");
        ScriptedConverterClient healthy = scenario.NewClient("converter-healthy-client");
        scenario.Handshake(failing);
        scenario.Handshake(healthy);
        Assert.That(scenario.Server.SessionCountForTests, Is.EqualTo(2));

        UnionDataList bad = scenario.ClientMemory.CollectablePool.Acquire<UnionDataList>();
        bad.PutLast(new UnionData(true));
        bad.PutLast(new UnionData((ushort)1));
        bad.PutLast(new UnionData((byte)1));
        bad.PutLast(new UnionData((ushort)0));
        bad.PutLast(new UnionData(new MultiRefByteArray(new byte[8])));
        failing.SendRawFrame(bad);

        scenario.Server.PumpForTests();

        Assert.That(scenario.Server.SessionCountForTests, Is.EqualTo(1),
            "only the failing session is closed");

        healthy.SendOuterRequest(1, 8);
        scenario.Server.PumpForTests();
        Assert.That(scenario.Handler.WaitForRequests(1, 2000), Is.True);
        Assert.That(scenario.Handler.Respond(0, 10), Is.EqualTo(SendResult.Ok));
        scenario.Server.PumpForTests();

        healthy.SendPoll();
        scenario.Server.PumpForTests();
        healthy.PumpAndSend();
        Assert.That(healthy.WaitForUserFrames(1, 2000), Is.True);
    }

    [Test]
    public void Uplink_WhenQueueIsFull_ReturnsBufferOverflowAndRecoversAfterDrain()
    {
        using var scenario = new Scenario();
        scenario.Start();
        scenario.Handler.HoldResponses = true;
        ScriptedConverterClient client = scenario.NewClient();
        scenario.Handshake(client);

        client.SendOuterRequest(1, 8);
        scenario.Server.PumpForTests();
        Assert.That(scenario.Handler.WaitForRequests(1, 2000), Is.True);

        int liveBefore = scenario.WrapperMemory.Live;
        IReadOnlyList<SendResult> results =
            scenario.Handler.RespondMany(0, RRConverterProtocol.OutboxCapacity + 1, 1);

        Assert.That(results[RRConverterProtocol.OutboxCapacity - 1],
            Is.EqualTo(SendResult.Ok));
        Assert.That(results[RRConverterProtocol.OutboxCapacity],
            Is.EqualTo(SendResult.BufferOverflow));
        Assert.That(scenario.WrapperMemory.Live,
            Is.EqualTo(liveBefore + RRConverterProtocol.OutboxCapacity),
            "the rejected frame is released; only the queued frames stay live");

        scenario.Server.PumpForTests();
        scenario.Server.PumpForTests();

        Assert.That(scenario.Handler.Respond(0, 1), Is.EqualTo(SendResult.Ok),
            "a later response after the queue drains is accepted");
    }

    [Test]
    public void Inbox_WhenFull_RejectsTheSegmentAndTheClientRetries()
    {
        using var scenario = new Scenario(requestTtlMs: 30000, responseTtlMs: 30000);
        scenario.Start();
        scenario.Handler.HoldResponses = true;
        ScriptedConverterClient client = scenario.NewClient();
        scenario.Handshake(client);

        UnionDataList template = client.BuildDataPacket(1, 8);

        for (int i = 0; i < RRConverterProtocol.InboundQueueCapacity + 1; i++)
        {
            client.SendRawFrame(template.Clone(scenario.ClientMemory.CollectablePool));
        }

        scenario.Server.PumpForTests();

        Assert.That(scenario.Handler.WaitForRequests(1, 5000), Is.True);
        Assert.That(scenario.Handler.RequestCount, Is.EqualTo(1),
            "the duplicates are deduplicated by the link");

        IReadOnlyList<ScriptedConverterClient.SegmentHandler> segments = client.Segments;

        for (int i = 1; i <= RRConverterProtocol.InboundQueueCapacity; i++)
        {
            Assert.That(segments[i].ReceivedMessageCount, Is.GreaterThan(0),
                "every accepted data segment is answered");
        }

        Assert.That(segments[RRConverterProtocol.InboundQueueCapacity + 1].ReceivedMessageCount,
            Is.Zero, "the rejected segment is not answered");

        client.SendRawFrame(template.Clone(scenario.ClientMemory.CollectablePool));
        scenario.Server.PumpForTests();

        segments = client.Segments;
        Assert.That(segments[RRConverterProtocol.InboundQueueCapacity + 2].ReceivedMessageCount,
            Is.GreaterThan(0), "the retried segment is accepted and answered");
    }

    [Test]
    public void Downlink_WhenSendFailsMidBatch_RequeuesOnlyTheUnsentRemainder()
    {
        using var scenario = new Scenario(requestTtlMs: 30000, responseTtlMs: 30000);
        scenario.Start();
        scenario.Handler.HoldResponses = true;
        ScriptedConverterClient client = scenario.NewClient();
        scenario.Handshake(client);

        client.SendOuterRequest(1, 8);
        scenario.Server.PumpForTests();
        Assert.That(scenario.Handler.WaitForRequests(1, 2000), Is.True);

        Assert.That(scenario.Handler.Respond(0, 10), Is.EqualTo(SendResult.Ok));
        Assert.That(scenario.Handler.Respond(0, 20), Is.EqualTo(SendResult.Ok));
        Assert.That(scenario.Handler.Respond(0, 30), Is.EqualTo(SendResult.Ok));
        Assert.That(scenario.Handler.WaitForSentResponses(3, 2000), Is.True);

        scenario.Server.PumpForTests();

        client.SendPoll();
        scenario.Network.RejectServerToClientAtSend(
            scenario.Network.ServerToClientSendCount + 2);
        scenario.Server.PumpForTests();
        client.PumpAndSend();

        Assert.That(client.UserFrames, Has.Count.EqualTo(1),
            "the first response is sent before the failed send");

        scenario.Network.Advance(RRConverterProtocol.DeliveryRetryBaseIntervalMilliseconds + 50);
        scenario.Server.PumpForTests();

        client.SendPoll();
        scenario.Server.PumpForTests();
        client.PumpAndSend();

        Assert.That(client.WaitForUserFrames(3, 3000), Is.True);

        var ordinals = new List<uint>();

        foreach (ScriptedConverterClient.ReceivedUserFrame frame in client.UserFrames)
        {
            ordinals.Add(frame.Header.Ordinal);
        }

        Assert.That(ordinals, Is.EqualTo(new[] { 1u, 2u, 3u }),
            "ordinals: " + string.Join(",", ordinals));

        scenario.Server.Stop();
        scenario.Server.PumpForTests();

        Assert.That(scenario.WrapperMemory.Live, Is.Zero,
            "the sent, failed, and requeued payloads are released exactly once");
        Assert.That(scenario.WrapperMemory.Errors, Is.Zero);
    }

    [Test]
    public void Downlink_WhenFull_ReleasesTheOverflowAndRetries()
    {
        using var scenario = new Scenario(requestTtlMs: 30000, responseTtlMs: 30000);
        scenario.Start();
        scenario.Handler.HoldResponses = true;
        ScriptedConverterClient client = scenario.NewClient();
        scenario.Handshake(client);

        client.SendOuterRequest(1, 8);
        scenario.Server.PumpForTests();
        Assert.That(scenario.Handler.WaitForRequests(1, 2000), Is.True);

        const int responseCount = 512;
        scenario.Handler.RespondMany(0, responseCount, 4);
        Assert.That(scenario.Handler.WaitForSentResponses(responseCount, 5000), Is.True);

        scenario.Server.PumpForTests();

        scenario.Network.Advance(RRConverterProtocol.MaxHoldMilliseconds);
        scenario.Server.PumpForTests();

        ScriptedConverterClient.SegmentHandler firstPoll = client.SendPoll();
        scenario.Server.PumpForTests();
        client.PumpAndSend();

        Assert.That(firstPoll.LastMessageCount,
            Is.EqualTo(RRConverterProtocol.MaxBatchMessageCount),
            "the overflowing downlink answers a full batch");

        int guard = 0;

        while (client.UserFrames.Count < responseCount && guard++ < 40)
        {
            client.SendPoll();
            scenario.Server.PumpForTests();
            client.PumpAndSend();
        }

        Assert.That(client.WaitForUserFrames(responseCount, 5000), Is.True);
        Assert.That(client.UserFrames, Has.Count.EqualTo(responseCount),
            "the delivery manager retries every overflowed packet");

        scenario.Server.Stop();
        scenario.Server.PumpForTests();

        Assert.That(scenario.WrapperMemory.Live, Is.Zero,
            "the overflowed clones are released exactly once");
        Assert.That(scenario.WrapperMemory.Errors, Is.Zero);
    }

    [Test]
    public void Ownership_WhenStopped_ReleasesEveryInboundAndOutboundPayload()
    {
        using var scenario = new Scenario();
        scenario.Start();
        scenario.Handler.HoldResponses = true;
        ScriptedConverterClient client = scenario.NewClient();
        scenario.Handshake(client);

        client.SendOuterRequest(1, 8);
        scenario.Server.PumpForTests();
        Assert.That(scenario.Handler.WaitForRequests(1, 2000), Is.True);
        Assert.That(scenario.Handler.Respond(0, 10), Is.EqualTo(SendResult.Ok));

        client.SendPoll();
        scenario.Server.PumpForTests();

        client.SendOuterRequest(2, 8);

        scenario.Server.Stop();
        scenario.Server.PumpForTests();

        Assert.That(scenario.WrapperMemory.Live, Is.Zero,
            "every inbound and outbound payload is released exactly once");
        Assert.That(scenario.WrapperMemory.Errors, Is.Zero);
    }

    [Test]
    public void InnerStop_WhenInnerStops_InvalidatesTheServerAndInvokesOnStopped()
    {
        using var scenario = new Scenario();
        scenario.Start();
        ScriptedConverterClient client = scenario.NewClient();
        scenario.Handshake(client);

        scenario.Inner.Stop(new Unknown("test-inner-stop"));

        Assert.That(scenario.Server.IsValid, Is.False);
        Assert.That(scenario.Server.IsStarted, Is.False);
        Assert.That(scenario.StopCount, Is.EqualTo(1));
        Assert.That(scenario.Stopped[0], Is.InstanceOf<ChainFail>());
    }

    [Test]
    public void Pump_WithProductionThread_RunsEveryResponseAndHeldHandleOnThePumpThread()
    {
        int testThread = Environment.CurrentManagedThreadId;
        using var scenario = new Scenario(startPumpThread: true, requestTtlMs: 30000,
            responseTtlMs: 30000);
        scenario.Start();
        scenario.Handler.AutoRespond = true;
        scenario.Handler.HoldResponses = false;

        var clients = new List<ClientPair>();

        for (int i = 0; i < 2; i++)
        {
            var pair = new ClientPair(scenario, "production-client-" + i);
            clients.Add(pair);
        }

        foreach (ClientPair pair in clients)
        {
            pair.Start();
            pair.SendRequest(1, 16);
        }

        foreach (ClientPair pair in clients)
        {
            Assert.That(pair.Handler.WaitForResponse(5000), Is.True);
        }

        Assert.That(scenario.Server.PumpThreadIdForTests, Is.Not.Zero);
        Assert.That(scenario.Server.PumpThreadIdForTests, Is.Not.EqualTo(testThread));

        foreach (int threadId in scenario.Network.ResponseThreadIds)
        {
            Assert.That(threadId, Is.EqualTo(scenario.Server.PumpThreadIdForTests),
                "every inner response handle send runs on the server pump thread");
        }

        foreach (int threadId in scenario.Network.RequestThreadIds)
        {
            Assert.That(threadId, Is.Not.EqualTo(scenario.Server.PumpThreadIdForTests),
                "OnRequested runs on the carrier thread, not the server pump thread");
        }

        foreach (ClientPair pair in clients)
        {
            Assert.That(pair.Client.PumpThreadIdForTests, Is.Not.Zero);
            Assert.That(pair.Client.PumpThreadIdForTests,
                Is.Not.EqualTo(scenario.Server.PumpThreadIdForTests));
        }
    }

    private static ScriptedConverterClient.SegmentHandler LastSegment(
        ScriptedConverterClient client)
    {
        IReadOnlyList<ScriptedConverterClient.SegmentHandler> segments = client.Segments;
        return segments[segments.Count - 1];
    }

    private sealed class ClientPair : IDisposable
    {
        private readonly Scenario _scenario;
        private readonly FakeRRUnreliableClient _inner;
        private readonly RRUnreliableToRRReliableClient _client;
        private readonly MemoryRental _memory = new MemoryRental();

        public ClientPair(Scenario scenario, string clientId)
        {
            _scenario = scenario;
            _inner = new FakeRRUnreliableClient(scenario.Network, clientId,
                TimeSpan.FromMilliseconds(scenario.RequestTtlMs), scenario.Logger, _memory,
                scenario.Network.Clock);
            _client = new RRUnreliableToRRReliableClient(_inner, _memory, scenario.Logger,
                scenario.Network.TimerFactory, scenario.Network.Clock, true, 32,
                work => work());
            Handler = new RecordingRRReliableRequestHandler();
            scenario.Track(this);
        }

        public RRUnreliableToRRReliableClient Client => _client;

        public RecordingRRReliableRequestHandler Handler { get; }

        public void Start()
        {
            Assert.That(_client.Start(_ => { }), Is.True);
        }

        public void SendRequest(ushort requestId, int payloadSize)
        {
            UnionDataList frame = _memory.CollectablePool.Acquire<UnionDataList>();
            frame.PutLast(new UnionData(new MultiRefByteArray(new byte[payloadSize])));
            Assert.That(_client.Request(frame, Handler), Is.EqualTo(SendResult.Ok));
        }

        public void Dispose()
        {
            _client.Stop();
        }
    }

    private sealed class Scenario : IDisposable
    {
        private readonly object _stopLock = new object();
        private readonly List<StopReason> _stopped = new List<StopReason>();
        private readonly List<ScriptedConverterClient> _clients =
            new List<ScriptedConverterClient>();
        private readonly List<ClientPair> _pairs = new List<ClientPair>();
        private int _stopCount;

        public Scenario(bool startPumpThread = false, int requestTtlMs = DefaultRequestTtlMilliseconds,
            int responseTtlMs = DefaultResponseTtlMilliseconds)
        {
            RequestTtlMs = requestTtlMs;
            ResponseTtlMs = responseTtlMs;
            Network = new FakeRRUnreliableNetwork();
            WrapperMemory = new TrackingMemoryRental();
            InnerMemory = new MemoryRental();
            ClientMemory = new MemoryRental();
            Logger = new Logger(Array.Empty<ILogConsumer>());

            Inner = new FakeRRUnreliableServer(Network,
                TimeSpan.FromMilliseconds(responseTtlMs), Logger, InnerMemory, Network.Clock);
            Server = new RRUnreliableToRRReliableServer(Inner, WrapperMemory, Logger,
                Network.TimerFactory, Network.Clock, startPumpThread, work => work());
            Handler = new ScriptedRRReliableServerHandler(WrapperMemory);
            Assert.That(Server.Init(Handler), Is.True);
            HoldMilliseconds = RRConverterProtocol.HoldMilliseconds(requestTtlMs, responseTtlMs);
        }

        public FakeRRUnreliableNetwork Network { get; }

        public TrackingMemoryRental WrapperMemory { get; }

        public MemoryRental InnerMemory { get; }

        public MemoryRental ClientMemory { get; }

        public Logger Logger { get; }

        public FakeRRUnreliableServer Inner { get; }

        public RRUnreliableToRRReliableServer Server { get; }

        public ScriptedRRReliableServerHandler Handler { get; }

        public int RequestTtlMs { get; }

        public int ResponseTtlMs { get; }

        public int HoldMilliseconds { get; }

        public int StopCount => Volatile.Read(ref _stopCount);

        public IReadOnlyList<StopReason> Stopped
        {
            get
            {
                lock (_stopLock)
                {
                    return _stopped.ToArray();
                }
            }
        }

        public void Start()
        {
            Assert.That(TryStart(), Is.True);
        }

        public bool TryStart()
        {
            return Server.Start(reason =>
            {
                lock (_stopLock)
                {
                    _stopped.Add(reason);
                }

                Interlocked.Increment(ref _stopCount);
            });
        }

        public void Track(ClientPair pair)
        {
            _pairs.Add(pair);
        }

        public ScriptedConverterClient NewClient(string clientId = "converter-server-client")
        {
            var client = new ScriptedConverterClient(Network, clientId,
                TimeSpan.FromMilliseconds(RequestTtlMs), Logger, ClientMemory);
            client.Start();
            _clients.Add(client);
            return client;
        }

        public ScriptedConverterClient.ControlResponse Handshake(ScriptedConverterClient client)
        {
            client.SendHandshake(Server.MessageMaxByteSize, RequestTtlMs);
            Server.PumpForTests();
            Assert.That(client.WaitForControlResponses(1, 2000), Is.True);

            ScriptedConverterClient.ControlResponse response = client.ControlResponses[0];
            Assert.That(response.Kind, Is.EqualTo(RRConverterControlKind.HandshakeAccepted));
            return response;
        }

        public void Dispose()
        {
            try
            {
                Server.Stop();
            }
            catch (Exception)
            {
                // The test already observed the stop result.
            }

            foreach (ClientPair pair in _pairs)
            {
                pair.Dispose();
            }

            foreach (ScriptedConverterClient client in _clients)
            {
                client.Dispose();
            }

            try
            {
                Inner.Stop();
            }
            catch (Exception)
            {
                // The test already observed the stop result.
            }

            Logger.Dispose();
        }
    }
}
