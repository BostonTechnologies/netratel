using System.Threading;
using System.Threading.Tasks;
using NetRatel.Shared.Contracts.ComputerUse;

namespace NetRatel.Client.Service.ComputerUse;

internal static partial class ComputerUseHost
{
    private static ComputerUseBinding BindInstalled(ComputerUseOptions settings, int tenantId) =>
        new(null, null, ComputerUseContract.Unsupported);

    internal static Task<int> RunHelperAsync(string name, CancellationToken token) => Task.FromResult(2);
}
