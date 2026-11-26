namespace SteamLuaManager.Services;

public sealed class MissingDepotKeysException(int appId)
    : InvalidOperationException(L.Get("Depot_KeyStoreEmpty", appId));
