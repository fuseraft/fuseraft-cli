namespace fuseraft.Infrastructure.KeyStore;

public static class ApiKeyStoreFactory
{
    public static IApiKeyStore Create()
    {
        if (OperatingSystem.IsWindows())
            return new WindowsCredentialManagerStore();

        if (OperatingSystem.IsMacOS())
            return new MacOsKeychainStore();

        if (OperatingSystem.IsLinux())
        {
            var store = new SecretToolKeyStore();
            if (store.IsAvailable) return store;
            return new UnavailableKeyStore(
                "fuseraft reaches your keyring through secret-tool, which isn't installed. Install it (it comes with libsecret; " +
                "the package is libsecret-tools on Debian and Ubuntu) and try again.");
        }

        return new UnavailableKeyStore();
    }
}
