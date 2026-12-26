namespace HvRDP.Tests.MultiplexingGfx;

internal static class Check
{
    internal static HvRdpProtocolException Reject(Action action,
        HvRdpErrorCode expected = HvRdpErrorCode.ProtocolViolation)
    {
        var error = Assert.ThrowsExactly<HvRdpProtocolException>(action);
        Assert.AreEqual(expected, error.ErrorCode, error.Message);
        return error;
    }

    internal static byte[] Pattern(int size)
    {
        var bytes = new byte[size];
        new Random(307).NextBytes(bytes);
        return bytes;
    }
}
