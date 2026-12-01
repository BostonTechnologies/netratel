using Grpc.Core;
using Microsoft.AspNetCore.TestHost;
using Xunit;

namespace NetRatel.Tests.API;

internal static class GatewayStreamAssertions
{
    public static async Task AssertClosedOnReplacementAsync(Func<CancellationToken, Task<bool>> read)
    {
        try
        {
            Assert.False(await read(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));
        }
        catch (RpcException exception) when (exception.StatusCode == StatusCode.Unavailable &&
            exception.Status.DebugException is IOException { InnerException: HttpResetTestException reset })
        {
            // Cancelling an outstanding server-side read can surface as an HTTP/2 CANCEL reset in TestHost.
            const int http2Cancel = 0x8;
            Assert.Equal(http2Cancel, reset.ErrorCode);
        }
    }
}
