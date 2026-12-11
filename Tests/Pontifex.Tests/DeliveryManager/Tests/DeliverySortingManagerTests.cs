using System;
using System.Collections.Generic;
using Actuarius.Collections;
using Actuarius.Memory;
using Pontifex.Delivery;
using Pontifex.Tests.Delivery.Harness;
using Pontifex.Utils;

namespace Pontifex.Tests.Delivery
{
    [TestFixture]
    [Category("DeliveryManager")]
    public sealed class DeliverySortingManagerTests : TrackedFixture
    {
        private static readonly DateTime T0 = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private const int MaxMsgSize = 100;
        private static IDeliveryAttemptScheduler Scheduler => new RetryDeliveryScheduler(TimeSpan.FromSeconds(10));

        private UnionDataList DataList(params byte[] bytes)
        {
            var data = CPool.Acquire<UnionDataList>();
            if (bytes.Length > 0)
            {
                var buf = Pool.Acquire(bytes.Length);
                Buffer.BlockCopy(bytes, 0, buf.Array, buf.Offset, bytes.Length);
                buf.AddRef();
                data.PutLast(new UnionData((IMultiRefReadOnlyByteArray)buf));
                buf.Release();
            }
            return data;
        }

        private DeliveryManager NewManager()
        {
            var manager = new DeliveryManager(MaxMsgSize, Pool, CPool);
            AddCleanup(manager.Clear);
            return manager;
        }

        private DeliverySortingManager NewSortingManager(DeliveryManager inner)
        {
            var sorting = new DeliverySortingManager(inner);
            AddCleanup(sorting.Clear);
            return sorting;
        }

        private List<UnionDataList> CaptureAll(DeliveryManager dm, DateTime? now = null)
        {
            var sent = new List<UnionDataList>();
            dm.ProcessOutgoing(Scheduler, now ?? T0,
                new ConsumerDelegate<UnionDataList>(x => { sent.Add(x); TrackCaptured(x); return true; }));
            return sent;
        }

        [Test]
        public void AheadIdsBuffered_ReceivedInOrder()
        {
            var inner = NewManager();
            var sorted = NewSortingManager(inner);
            var sender = NewManager();

            sender.ScheduleDelivery(DataList(1), out _);
            sender.ScheduleDelivery(DataList(3), out _);
            sender.ScheduleDelivery(DataList(2), out _);
            var outbound = CaptureAll(sender);
            Assert.That(outbound, Has.Count.EqualTo(3));

            var received = new List<(DeliveryId id, byte[] data)>();
            sorted.Received += (id, d) =>
            {
                var element = d.Elements[0].Bytes!;
                var bytes = new byte[element.Count];
                element.CopyTo(bytes, 0, 0, element.Count);
                received.Add((id, bytes));
                d.Release();
            };

            foreach (var msg in outbound)
            {
                msg.AddRef();
                inner.ProcessIncoming(msg);
            }

            Assert.That(received.Count, Is.EqualTo(3));
            Assert.That(received[0].id, Is.EqualTo(new DeliveryId(1)));
            Assert.That(received[1].id, Is.EqualTo(new DeliveryId(2)));
            Assert.That(received[2].id, Is.EqualTo(new DeliveryId(3)));
        }

        [Test]
        public void SingleMessage_PassesThroughInOrder()
        {
            var inner = NewManager();
            var sorted = NewSortingManager(inner);
            var sender = NewManager();

            sender.ScheduleDelivery(DataList(42), out _);
            var outbound = CaptureAll(sender);

            byte[]? received = null;
            sorted.Received += (_, d) =>
            {
                var element = d.Elements[0].Bytes!;
                received = new byte[element.Count];
                element.CopyTo(received, 0, 0, element.Count);
                d.Release();
            };

            var msg = outbound[0];
            msg.AddRef();
            inner.ProcessIncoming(msg);

            Assert.That(received, Is.Not.Null);
            Assert.That(received![0], Is.EqualTo(42));
        }

        [Test]
        public void Clear_StopsFurtherProcessing()
        {
            var inner = NewManager();
            var sorted = NewSortingManager(inner);
            var sender = NewManager();

            sender.ScheduleDelivery(DataList(1), out _);
            var outbound = CaptureAll(sender);

            sorted.Clear();

            int receivedCount = 0;
            sorted.Received += (_, d) => { receivedCount++; d.Release(); };

            foreach (var msg in outbound)
            {
                msg.AddRef();
                inner.ProcessIncoming(msg);
            }

            Assert.That(receivedCount, Is.EqualTo(0));
        }

        [Test]
        public void DuplicateMessage_NotSentToSorter()
        {
            var inner = NewManager();
            var sorted = NewSortingManager(inner);
            var sender = NewManager();

            sender.ScheduleDelivery(DataList(1), out _);
            var outbound = CaptureAll(sender);
            var msg = outbound[0];

            int received = 0;
            sorted.Received += (_, d) => { received++; d.Release(); };

            msg.AddRef();
            inner.ProcessIncoming(msg);
            msg.AddRef();
            inner.ProcessIncoming(msg);

            Assert.That(received, Is.EqualTo(1));
        }

        [Test]
        public void BusyOrder_MultipleBatches_ReceivedInOrder()
        {
            var inner = NewManager();
            var sorted = NewSortingManager(inner);
            var sender = NewManager();

            for (ushort i = 1; i <= 10; i++)
                sender.ScheduleDelivery(DataList((byte)i), out _);
            var outbound = CaptureAll(sender);
            Assert.That(outbound, Has.Count.EqualTo(10));

            var received = new List<DeliveryId>();
            sorted.Received += (id, d) => { received.Add(id); d.Release(); };

            foreach (var msg in outbound)
            {
                msg.AddRef();
                inner.ProcessIncoming(msg);
            }

            Assert.That(received.Count, Is.EqualTo(10));
            for (int i = 0; i < 10; i++)
                Assert.That(received[i].Id, Is.EqualTo(i + 1));
        }

        [Test]
        public void FirstIdArrivesLate_BothDeliveredInOrder()
        {
            // Transport reordering delivers packet 2 before packet 1. The sorter's expected base is
            // the delivery manager's first id, so packet 2 is held until packet 1 arrives.
            var inner = NewManager();
            var sorted = NewSortingManager(inner);
            var sender = NewManager();

            var t0 = T0;

            sender.ScheduleDelivery(DataList(1), out _); // DeliveryId=1
            var msg1batch = CaptureAll(sender, t0);
            Assert.That(msg1batch, Has.Count.EqualTo(1));

            sender.ScheduleDelivery(DataList(2), out _); // DeliveryId=2
            var msg2batch = CaptureAll(sender, t0 + TimeSpan.FromMilliseconds(50));
            Assert.That(msg2batch, Has.Count.EqualTo(1));

            var received = new List<DeliveryId>();
            sorted.Received += (id, d) => { received.Add(id); d.Release(); };

            bool failed = false;
            sorted.FailedToSort += () => failed = true;

            // deliver packet 2 first (reordered) — it is held because the base id 1 is missing
            var msg2 = msg2batch[0];
            msg2.AddRef();
            inner.ProcessIncoming(msg2);

            Assert.That(received, Is.Empty, "the later id must not be delivered ahead of the base id");

            // now deliver packet 1 — the gap fills and both messages are delivered in order
            var msg1 = msg1batch[0];
            msg1.AddRef();
            inner.ProcessIncoming(msg1);

            Assert.That(failed, Is.False);
            Assert.That(received.Count, Is.EqualTo(2));
            Assert.That(received[0], Is.EqualTo(new DeliveryId(1)));
            Assert.That(received[1], Is.EqualTo(new DeliveryId(2)));
        }

        [Test]
        public void LateFirstId_ThenLaterMessagesStayOrdered()
        {
            // A late first id fills its gap and the sequence continues in order afterwards.
            var inner = NewManager();
            var sorted = NewSortingManager(inner);
            var sender = NewManager();

            var t0 = T0;

            sender.ScheduleDelivery(DataList(1), out _); // DeliveryId=1
            var msg1batch = CaptureAll(sender, t0);
            Assert.That(msg1batch, Has.Count.EqualTo(1));

            sender.ScheduleDelivery(DataList(2), out _); // DeliveryId=2
            var msg2batch = CaptureAll(sender, t0 + TimeSpan.FromMilliseconds(50));
            Assert.That(msg2batch, Has.Count.EqualTo(1));

            var received = new List<DeliveryId>();
            sorted.Received += (id, d) => { received.Add(id); d.Release(); };

            // deliver packet 2 first, then the missing packet 1
            var msg2 = msg2batch[0];
            msg2.AddRef();
            inner.ProcessIncoming(msg2);

            var msg1 = msg1batch[0];
            msg1.AddRef();
            inner.ProcessIncoming(msg1);

            // a new message with the next delivery id is accepted and delivered
            sender.ScheduleDelivery(DataList(3), out _); // DeliveryId=3
            var third = CaptureAll(sender);

            foreach (var msg in third)
            {
                msg.AddRef();
                inner.ProcessIncoming(msg);
            }

            Assert.That(received.Count, Is.EqualTo(3));
            Assert.That(received[0], Is.EqualTo(new DeliveryId(1)));
            Assert.That(received[1], Is.EqualTo(new DeliveryId(2)));
            Assert.That(received[2], Is.EqualTo(new DeliveryId(3)));
        }

        [Test]
        public void AfterClear_FailedToSortFiresOnNextMessage()
        {
            var inner = NewManager();
            var sorted = NewSortingManager(inner);
            var sender = NewManager();

            // send two messages so the dedup window has entries
            sender.ScheduleDelivery(DataList(1), out _); // PacketId=1
            sender.ScheduleDelivery(DataList(2), out _); // PacketId=2
            var outbound = CaptureAll(sender);
            // process both so dedup window covers 1..2
            foreach (var msg in outbound)
            {
                msg.AddRef();
                inner.ProcessIncoming(msg);
            }

            sorted.Clear();

            bool failed = false;
            sorted.FailedToSort += () => failed = true;

            // send a third message with fresh PacketId=3 → passes Deduplicator as New
            sender.ScheduleDelivery(DataList(3), out _);
            var third = CaptureAll(sender);
            foreach (var msg in third)
            {
                msg.AddRef();
                inner.ProcessIncoming(msg);
            }

            Assert.That(failed, Is.True);
        }
    }
}
