using System.Text;
using Foundation;
using Goal.Core;
using Security;

namespace Goal.iOS;

/// <summary>Device-only, unlocked Apple Keychain entry. No plaintext or iCloud fallback.</summary>
public sealed class IosApiKeyStore : IApiKeyStore
{
    private const string Service = "com.vajetaitau.goal.gemini";
    private const string Account = "user-api-key";
    private readonly SemaphoreSlim _gate = new(1, 1);

    public bool CanPersist => true;
    public string StorageDescription => "The API key is stored in this iPhone’s Apple Keychain, available only while unlocked, and is not synced to iCloud.";

    public async Task<string?> GetAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                using var query = Query();
                using var record = SecKeyChain.QueryAsRecord(query, out var status);
                if (status == SecStatusCode.ItemNotFound) return null;
                EnsureSuccess(status, "read");
                using var data = record?.ValueData;
                if (data is null)
                    throw new QuizStorageException("The saved API key could not be read. Remove it in Settings and save your key again.");
                var bytes = data.ToArray();
                try { return Encoding.UTF8.GetString(bytes); }
                finally { Array.Clear(bytes); }
            }).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    public async Task SaveAsync(string apiKey)
    {
        if (string.IsNullOrWhiteSpace(apiKey) || apiKey.Length > 512 || apiKey.Any(char.IsControl))
            throw new QuizStorageException("Enter a valid Gemini API key before saving it.");
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await Task.Run(() =>
            {
                using var value = NSData.FromString(apiKey.Trim(), NSStringEncoding.UTF8);
                using var entry = Query();
                entry.ValueData = value;
                entry.Accessible = SecAccessible.WhenUnlockedThisDeviceOnly;
                entry.Synchronizable = false;
                var status = SecKeyChain.Add(entry);
                if (status == SecStatusCode.DuplicateItem)
                {
                    using var query = Query();
                    using var update = new SecRecord
                    {
                        ValueData = value,
                        Accessible = SecAccessible.WhenUnlockedThisDeviceOnly,
                        Synchronizable = false
                    };
                    status = SecKeyChain.Update(query, update);
                }
                EnsureSuccess(status, "save");
            }).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    public async Task ClearAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await Task.Run(() =>
            {
                using var query = Query();
                var status = SecKeyChain.Remove(query);
                if (status != SecStatusCode.ItemNotFound) EnsureSuccess(status, "remove");
            }).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private static SecRecord Query() => new(SecKind.GenericPassword) { Service = Service, Account = Account };

    private static void EnsureSuccess(SecStatusCode status, string action)
    {
        if (status == SecStatusCode.Success) return;
        if (status == SecStatusCode.InteractionNotAllowed)
            throw new QuizStorageException("Unlock your iPhone to access the saved API key, then try again.");
        throw new QuizStorageException($"Apple Keychain could not {action} the API key. Check that the app is correctly signed and try again. Your key has not been saved in plaintext.");
    }
}
