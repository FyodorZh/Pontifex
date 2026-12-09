using System;
using Actuarius.Memory;
using Pontifex.Utils;

namespace Pontifex.Tests.RR.RRUnreliableToRRReliable.Harness;

/// <summary>
/// Builds request payloads for the converted Direct pair.
/// </summary>
internal static class ConverterTestMessages
{
    /// <summary>
    /// Builds a frame with one byte-array element whose serialized size is exactly
    /// <paramref name="payloadSize"/> bytes.
    /// </summary>
    public static UnionDataList PayloadOfSize(ICollectablePool pool, int payloadSize)
    {
        // A one-element list has a one-byte count prefix. The array element costs one type byte,
        // the zig-zag var-int length prefix, and the bytes themselves.
        int arrayLength = payloadSize - 2;

        while (payloadSize - 2 - VarIntSize(arrayLength) != arrayLength)
        {
            arrayLength = payloadSize - 2 - VarIntSize(arrayLength);
        }

        UnionDataList message = pool.Acquire<UnionDataList>();
        message.PutLast(new UnionData(new MultiRefByteArray(new byte[arrayLength])));

        if (message.GetDataSize() != payloadSize)
        {
            message.Release();
            throw new InvalidOperationException(
                $"Could not build a payload of exactly {payloadSize} bytes.");
        }

        return message;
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
