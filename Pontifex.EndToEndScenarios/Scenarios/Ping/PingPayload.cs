using System;
using System.Collections.Generic;
using Actuarius.Memory;
using Pontifex.Utils;

namespace Pontifex.EndToEndScenarios.Scenarios.Ping
{
    /// <summary>
    /// Exact-size Ping payload codec. Size always means the serialized
    /// <see cref="UnionDataList.GetDataSize"/> value, and the array element uses the
    /// fixed layout: little-endian sequence in bytes 0..3, then a deterministic
    /// pattern for every following byte.
    /// </summary>
    public static class PingPayload
    {
        private const int MinimumPayloadSize = 10;
        private const int SequenceByteCount = 4;
        private const int MaximumLengthIterations = 64;

        public static int PayloadSize(UnionDataList message)
        {
            if (message is null)
            {
                throw new ArgumentNullException(nameof(message));
            }

            return message.GetDataSize();
        }

        public static UnionDataList Create(IMemoryRental memory, int payloadSize, int sequence)
        {
            if (memory is null)
            {
                throw new ArgumentNullException(nameof(memory));
            }

            if (payloadSize < MinimumPayloadSize)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(payloadSize),
                    "The payload size must be at least 10 bytes.");
            }

            int arrayLength = ResolveArrayLength(payloadSize);
            UnionDataList? message = null;
            try
            {
                var bytes = new byte[arrayLength];
                bytes[0] = unchecked((byte)sequence);
                bytes[1] = unchecked((byte)(sequence >> 8));
                bytes[2] = unchecked((byte)(sequence >> 16));
                bytes[3] = unchecked((byte)(sequence >> 24));
                for (int i = SequenceByteCount; i < bytes.Length; i++)
                {
                    bytes[i] = unchecked((byte)(sequence + i * 31));
                }

                message = memory.CollectablePool.Acquire<UnionDataList>();
                message.PutLast(new UnionData(new MultiRefByteArray(bytes)));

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

                throw;
            }
        }

        public static void CloneForEcho(
            UnionDataList source,
            IMemoryRental memory,
            out UnionDataList clone)
        {
            if (source is null)
            {
                throw new ArgumentNullException(nameof(source));
            }

            if (memory is null)
            {
                throw new ArgumentNullException(nameof(memory));
            }

            UnionDataList result = memory.CollectablePool.Acquire<UnionDataList>();
            try
            {
                int size = source.GetDataSize();
                if (size < MinimumPayloadSize)
                {
                    throw new InvalidOperationException("The source payload is too small to clone.");
                }

                if (source.Elements.Count != 1
                    || source.Elements[0].Type != UnionDataType.Array
                    || source.Elements[0].Bytes is null)
                {
                    throw new InvalidOperationException("The source payload must contain one array element.");
                }

                int expectedArrayLength = ResolveArrayLength(size);
                IMultiRefReadOnlyByteArray sourceBytes = source.Elements[0].Bytes!;
                if (sourceBytes.Count != expectedArrayLength)
                {
                    throw new InvalidOperationException("The source payload array has an unexpected length.");
                }

                var copy = new byte[expectedArrayLength];
                for (int i = 0; i < copy.Length; i++)
                {
                    copy[i] = sourceBytes[i];
                }

                result.PutLast(new UnionData(new MultiRefByteArray(copy)));
                if (result.GetDataSize() != size)
                {
                    throw new InvalidOperationException("The cloned payload changed its serialized size.");
                }

                clone = result;
            }
            catch
            {
                if (result.IsAlive)
                {
                    result.Release();
                }

                throw;
            }
        }

        public static void Validate(UnionDataList message, int expectedSize, int expectedSequence)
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

            if (message.Elements.Count != 1)
            {
                throw new InvalidOperationException("The payload must contain exactly one array element.");
            }

            UnionData element = message.Elements[0];
            if (element.Type != UnionDataType.Array || element.Bytes is null)
            {
                throw new InvalidOperationException("The payload element must be an array.");
            }

            int expectedArrayLength = ResolveArrayLength(expectedSize);
            IMultiRefReadOnlyByteArray bytes = element.Bytes;
            if (bytes.Count != expectedArrayLength)
            {
                throw new InvalidOperationException(
                    $"The payload array is {bytes.Count} bytes, not {expectedArrayLength}.");
            }

            int sequence = bytes[0]
                | (bytes[1] << 8)
                | (bytes[2] << 16)
                | (bytes[3] << 24);
            if (sequence != expectedSequence)
            {
                throw new InvalidOperationException(
                    $"The payload sequence is {sequence}, not {expectedSequence}.");
            }

            for (int i = SequenceByteCount; i < bytes.Count; i++)
            {
                byte expected = unchecked((byte)(expectedSequence + i * 31));
                if (bytes[i] != expected)
                {
                    throw new InvalidOperationException(
                        $"The payload pattern differs at index {i}.");
                }
            }
        }

        private static int ResolveArrayLength(int payloadSize)
        {
            int overhead = payloadSize - 2;
            int arrayLength = overhead;
            var seen = new HashSet<int>();
            for (int iteration = 0; iteration < MaximumLengthIterations; iteration++)
            {
                if (!seen.Add(arrayLength))
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(payloadSize),
                        $"The payload size {payloadSize} has no fixed-point array length.");
                }

                int next = payloadSize - 2 - VarIntSize(arrayLength);
                if (next == arrayLength)
                {
                    if (arrayLength < SequenceByteCount)
                    {
                        throw new ArgumentOutOfRangeException(
                            nameof(payloadSize),
                            "The payload is too small for the sequence prefix.");
                    }

                    return arrayLength;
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
