using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Grpc.Core;

namespace NetRatel.Client.Service.Gateway;

internal static class GatewayFailure
{
    public static bool AllLeaves(Exception failure, Func<Exception, bool> matches) =>
        failure is AggregateException aggregate
            ? aggregate.InnerExceptions.Count > 0 && aggregate.InnerExceptions.All(inner => AllLeaves(inner, matches))
            : matches(failure);

    public static bool IsOwnerCancellation(Exception failure, CancellationToken owner) =>
        owner.IsCancellationRequested && AllLeaves(failure,
            leaf => leaf is OperationCanceledException cancelled && cancelled.CancellationToken == owner ||
                leaf is RpcException { StatusCode: StatusCode.Cancelled, Status.DebugException: OperationCanceledException rpcCancellation }
                    && rpcCancellation.CancellationToken == owner);

    public static string Describe(Exception failure)
    {
        IEnumerable<Exception> leaves = failure is AggregateException aggregate
            ? aggregate.Flatten().InnerExceptions
            : [failure];
        return $"{failure.GetType().Name} [{string.Join(", ", leaves.Take(4).Select(DescribeLeaf))}]";
    }

    private static string DescribeLeaf(Exception leaf)
    {
        var kind = leaf is RpcException rpc ? $"RpcException/{rpc.StatusCode}" : leaf.GetType().Name;
        var frames = new StackTrace(leaf, fNeedFileInfo: false).GetFrames().Select(frame => frame.GetMethod())
            .OfType<System.Reflection.MethodBase>().Take(4)
            .Select(method => $"{method.DeclaringType?.Name}.{method.Name}");
        return $"{kind} ({string.Join(" <- ", frames)})";
    }
}
