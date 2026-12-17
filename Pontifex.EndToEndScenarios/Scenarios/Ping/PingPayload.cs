using System;
using Actuarius.Memory;
using Pontifex.Utils;

namespace Pontifex.EndToEndScenarios.Scenarios.Ping
{
    /// <summary>
    /// Exact-size Ping payload codec. Size always means the serialized
    /// <see cref="UnionDataList.GetDataSize"/> value, and the array element uses the
    /// fixed layout: little-endian sequence in bytes 0..3, then a deterministic
    /// pattern for every following byte. Payload byte buffers are rented from the
    /// shared recyclable pool and released with the owning <see cref="UnionDataList"/>.
    /// </summary>
    public static class PingPayload
    {
        private const int MinimumPayloadSize = 10;
        private const int SequenceByteCount = 4;

        public static UnionDataList Create(IMemoryRental memory, int payloadSize, int sequence)
        {
            if (memory is null)
            {
                throw new ArgumentNullException(nameof(memory));
            }

            int arrayLength = ResolveArrayLength(payloadSize);
            IMultiRefByteArray? buffer = memory.SharedByteArraysPool.Acquire(arrayLength);
            UnionDataList? message = null;
            try
            {
                if (buffer.Count != arrayLength)
                {
                    throw new InvalidOperationException(
                        $"The acquired payload buffer is {buffer.Count} bytes, not {arrayLength}.");
                }

                byte[] bytes = buffer.Array;
                int offset = buffer.Offset;
                bytes[offset] = unchecked((byte)sequence);
                bytes[offset + 1] = unchecked((byte)(sequence >> 8));
                bytes[offset + 2] = unchecked((byte)(sequence >> 16));
                bytes[offset + 3] = unchecked((byte)(sequence >> 24));
                for (int i = SequenceByteCount; i < arrayLength; i++)
                {
                    bytes[offset + i] = unchecked((byte)(sequence + i * 31));
                }

                message = memory.CollectablePool.Acquire<UnionDataList>();
                message.PutLast(new UnionData((IMultiRefReadOnlyByteArray)buffer));
                buffer = null;

                if (message.GetDataSize() != payloadSize)
                {
                    throw new InvalidOperationException(
                        $"The constructed payload is {message.GetDataSize()} bytes, not {payloadSize}.");
                }

                return message;
            }
            catch
            {
                if (message is not null && message.IsAlive)
                {
                    message.Release();
                }

                if (buffer is not null)
                {
                    buffer.Release();
                }

                throw;
            }
        }

        public static void ValidateContent(UnionDataList message, int expectedSize)
        {
            ValidateCore(message, expectedSize, out int _);
        }

        public static void ValidateContent(
            UnionDataList message,
            int expectedSize,
            out int sequence)
        {
            ValidateCore(message, expectedSize, out sequence);
        }

        public static void Validate(UnionDataList message, int expectedSize, int expectedSequence)
        {
            ValidateCore(message, expectedSize, out int sequence);
            if (sequence != expectedSequence)
            {
                throw new InvalidOperationException(
                    $"The payload sequence is {sequence}, not {expectedSequence}.");
            }
        }

        private static void ValidateCore(
            UnionDataList message,
            int expectedSize,
            out int sequence)
        {
            if (message is null)
            {
                throw new ArgumentNullException(nameof(message));
            }

            if (expectedSize < MinimumPayloadSize)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(expectedSize),
                    "The expected payload size must be at least 10 bytes.");
            }

            if (message.GetDataSize() != expectedSize)
            {
                throw new InvalidOperationException(
                    $"The payload is {message.GetDataSize()} bytes, not {expectedSize}.");
            }

            if (message.Elements.Count != 1
                || message.Elements[0].Type != UnionDataType.Array
                || message.Elements[0].Bytes is null)
            {
                throw new InvalidOperationException("The payload must contain exactly one array element.");
            }

            IMultiRefReadOnlyByteArray bytes = message.Elements[0].Bytes!;
            int expectedArrayLength = ResolveArrayLength(expectedSize);
            if (bytes.Count != expectedArrayLength)
            {
                throw new InvalidOperationException(
                    $"The payload array is {bytes.Count} bytes, not {expectedArrayLength}.");
            }

            sequence = bytes[0]
                | (bytes[1] << 8)
                | (bytes[2] << 16)
                | (bytes[3] << 24);

            for (int i = SequenceByteCount; i < bytes.Count; i++)
            {
                byte expected = unchecked((byte)(sequence + i * 31));
                if (bytes[i] != expected)
                {
                    throw new InvalidOperationException(
                        $"The payload pattern differs at index {i}.");
                }
            }
        }

        private static int ResolveArrayLength(int payloadSize)
        {
            if (payloadSize < MinimumPayloadSize)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(payloadSize),
                    "The payload size must be at least 10 bytes.");
            }

            int arrayLength = payloadSize - 2;
            for (int iteration = 0; iteration < 8; iteration++)
            {
                int next = payloadSize - 2 - VarIntSize(arrayLength);
                if (next == arrayLength)
                {
                    return arrayLength;
                }

                if (next <= SequenceByteCount)
                {
                    break;
                }

                arrayLength = next;
            }

            throw new ArgumentOutOfRangeException(
                nameof(payloadSize),
                $"The payload size {payloadSize} has no fixed-point array length.");
        }

        private static int VarIntSize(int value)
        {
            uint encoded = unchecked((uint)(value << 1));
            int size = 1;
            while ((encoded >>= 7) != 0)
            {
                size++;
            }

            return size;
        }
    }
}
