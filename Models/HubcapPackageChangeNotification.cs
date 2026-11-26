using SteamLuaManager.Services;

namespace SteamLuaManager.Models;

public sealed record HubcapPackageChangeNotification(
    string Title,
    string Summary,
    IReadOnlyList<string> Details,
    IReadOnlyList<HubcapPackageChangeResult>? Results = null)
{
    public IReadOnlyList<HubcapPackageChangeResult> ChangedResults =>
        Results?.Where(result => result.Kind == HubcapPackageChangeKind.Changed).ToArray()
        ?? Array.Empty<HubcapPackageChangeResult>();
}
