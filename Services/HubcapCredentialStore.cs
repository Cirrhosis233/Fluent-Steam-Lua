namespace SteamLuaManager.Services;

public interface IHubcapCredentialStore
{
    bool HasSavedKey { get; }
    string? LoadKey();
    bool SaveKey(string? plainKey);
    bool ClearKey();
    event Action? CredentialChanged;
}

public sealed class HubcapCredentialStore : IHubcapCredentialStore, IDisposable
{
    private const string KeyEntropy = "FluentSteamLua.HubcapApiKey";

    private readonly ISettingsService _settingsService;
    private readonly object _operationLock = new();
    private readonly object _stateLock = new();
    private string _lastEncryptedKey;
    private bool _disposed;

    public HubcapCredentialStore(ISettingsService settingsService)
    {
        _settingsService = settingsService;
        _lastEncryptedKey = ReadEncryptedKey();
        _settingsService.SettingsChanged += OnSettingsChanged;
    }

    public event Action? CredentialChanged;

    public bool HasSavedKey => !string.IsNullOrEmpty(ReadEncryptedKey());

    public string? LoadKey()
    {
        lock (_operationLock)
        {
            var encrypted = ReadEncryptedKey();
            if (string.IsNullOrEmpty(encrypted))
                return null;

            return SecureTokenStorage.Unprotect(encrypted, KeyEntropy);
        }
    }

    public bool SaveKey(string? plainKey)
    {
        if (string.IsNullOrWhiteSpace(plainKey))
            return false;

        var trimmedKey = plainKey.Trim();
        var encrypted = SecureTokenStorage.Protect(trimmedKey, KeyEntropy);
        if (encrypted == null)
            return false;

        lock (_operationLock)
        {
            try
            {
                var settings = _settingsService.Load();
                settings.EncryptedHubcapApiKey = encrypted;
                _settingsService.Save(settings);

                // SettingsService.Save intentionally reports file errors through logging rather than
                // an exception. Confirm the ciphertext survived before reporting a successful save.
                var persisted = ReadEncryptedKey();
                if (!string.Equals(persisted, encrypted, StringComparison.Ordinal))
                    return false;

                var decrypted = SecureTokenStorage.Unprotect(persisted, KeyEntropy);
                if (!string.Equals(decrypted, trimmedKey, StringComparison.Ordinal))
                    return false;

                ObserveEncryptedKey(persisted);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    public bool ClearKey()
    {
        lock (_operationLock)
        {
            try
            {
                var settings = _settingsService.Load();
                if (string.IsNullOrEmpty(settings.EncryptedHubcapApiKey))
                {
                    ObserveEncryptedKey(string.Empty);
                    return true;
                }

                settings.EncryptedHubcapApiKey = string.Empty;
                _settingsService.Save(settings);

                var persisted = ReadEncryptedKey();
                if (!string.IsNullOrEmpty(persisted))
                    return false;

                ObserveEncryptedKey(string.Empty);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    private string ReadEncryptedKey()
    {
        try
        {
            return _settingsService.Load().EncryptedHubcapApiKey;
        }
        catch
        {
            return string.Empty;
        }
    }

    private void OnSettingsChanged(AppSettings settings) => ObserveEncryptedKey(settings.EncryptedHubcapApiKey);

    private void ObserveEncryptedKey(string? encryptedKey)
    {
        var normalized = encryptedKey ?? string.Empty;
        Action? changed = null;
        lock (_stateLock)
        {
            if (!string.Equals(_lastEncryptedKey, normalized, StringComparison.Ordinal))
            {
                _lastEncryptedKey = normalized;
                changed = CredentialChanged;
            }
        }
        changed?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _settingsService.SettingsChanged -= OnSettingsChanged;
    }
}
