using System.Security.Cryptography;
using System.Text;
using Android.Content;
using Android.Security.Keystore;
using Android.Util;
using Goal.Core;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;
using CipherMode = Javax.Crypto.CipherMode;

namespace Goal.Android;

/// <summary>
/// Stores the API key as authenticated ciphertext in the app's private no-backup
/// directory. The encryption key is generated in Android Keystore and is never exported.
/// </summary>
public sealed class AndroidApiKeyStore : IApiKeyStore
{
    private const string KeyAlias = "com.vajetaitau.goal.gemini-api-key.v1";
    private const string KeyStoreProvider = "AndroidKeyStore";
    private const byte EnvelopeVersion = 1;
    private const int IvLength = 12;
    private const int TagLength = 16;
    private const int MaximumKeyBytes = 4096;
    private const int MaximumEnvelopeBytes = 1 + IvLength + MaximumKeyBytes + TagLength;
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly byte[] StoragePurpose = Encoding.UTF8.GetBytes("Goal.GeminiApiKey.v1");
    private readonly string _directory;
    private readonly string _path;

    public AndroidApiKeyStore(Context context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var storage = context.NoBackupFilesDir
            ?? throw new InvalidOperationException("Android could not open this app's private storage.");
        _directory = Path.Combine(storage.AbsolutePath, "goal");
        _path = Path.Combine(_directory, "gemini-key.bin");
    }

    public bool CanPersist => true;

    public string StorageDescription =>
        "Your API key is encrypted on this device using Android Keystore and excluded from backups.";

    public Task<string?> GetAsync() => RunSerializedAsync(
        ReadKey,
        "The saved Gemini API key could not be opened. Enter it again in Settings, " +
        "or use Remove key to reset secure storage.");

    public Task SaveAsync(string apiKey)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new ArgumentException("Enter a Gemini API key to save.", nameof(apiKey));

        var normalized = apiKey.Trim();
        if (Utf8.GetByteCount(normalized) > MaximumKeyBytes)
            throw new ArgumentException("This API key is too long. Check that you copied only the key.", nameof(apiKey));

        return RunSerializedAsync(() =>
        {
            WriteKey(normalized);
            return true;
        }, "Android could not securely save the API key. Unlock your device and try again. " +
           "If this continues, use Remove key, then enter the key again.");
    }

    public Task ClearAsync() => RunSerializedAsync(() =>
    {
        // Remove ciphertext even if the device's Keystore is temporarily unavailable.
        using var file = OpenAtomicFile();
        file.Delete();
        if (File.Exists(_path) || File.Exists(_path + ".bak") || File.Exists(_path + ".new"))
            throw new IOException("Secure storage could not be removed.");

        using var keyStore = OpenKeyStore();
        if (keyStore.ContainsAlias(KeyAlias))
            keyStore.DeleteEntry(KeyAlias);
        return true;
    }, "Android could not finish removing the saved key. Unlock your device and try Remove key again.");

    private string? ReadKey()
    {
        // Older Android AtomicFile versions can retain the previous version as .bak.
        if (!File.Exists(_path) && !File.Exists(_path + ".bak"))
            return null;

        using var file = OpenAtomicFile();
        using var input = file.OpenRead()
            ?? throw new IOException("Secure storage could not be opened.");
        var envelope = new byte[MaximumEnvelopeBytes + 1];
        var length = 0;
        while (length < envelope.Length)
        {
            var read = input.Read(envelope, length, envelope.Length - length);
            if (read == 0)
                break;
            length += read;
        }

        if (length <= 1 + IvLength + TagLength || length > MaximumEnvelopeBytes || envelope[0] != EnvelopeVersion)
            throw new InvalidDataException("Invalid secure storage format.");

        using var keyStore = OpenKeyStore();
        using var key = keyStore.GetKey(KeyAlias, null)
            ?? throw new InvalidDataException("The device encryption key is no longer available.");
        using var cipher = Cipher.GetInstance("AES/GCM/NoPadding")
            ?? throw new InvalidOperationException("Secure encryption is unavailable.");
        using var parameters = new GCMParameterSpec(TagLength * 8, envelope.AsSpan(1, IvLength).ToArray());
        cipher.Init(CipherMode.DecryptMode, key, parameters);
        cipher.UpdateAAD(StoragePurpose);
        var plaintext = cipher.DoFinal(envelope, 1 + IvLength, length - 1 - IvLength)
            ?? throw new InvalidDataException("Secure storage could not be read.");
        try
        {
            var apiKey = Utf8.GetString(plaintext);
            if (string.IsNullOrWhiteSpace(apiKey))
                throw new InvalidDataException("The saved API key is empty.");
            return apiKey;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private void WriteKey(string apiKey)
    {
        Directory.CreateDirectory(_directory);
        using var keyStore = OpenKeyStore();
        var plaintext = Utf8.GetBytes(apiKey);
        byte[] ciphertext;
        byte[] iv;
        try
        {
            try
            {
                (iv, ciphertext) = Encrypt(keyStore, plaintext);
            }
            catch (Exception exception) when (exception is KeyPermanentlyInvalidatedException or UnrecoverableKeyException)
            {
                // A fresh user-supplied key can replace storage whose device key was invalidated.
                keyStore.DeleteEntry(KeyAlias);
                (iv, ciphertext) = Encrypt(keyStore, plaintext);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }

        if (iv.Length != IvLength)
            throw new InvalidOperationException("Android returned unsupported encryption parameters.");
        var envelope = new byte[1 + iv.Length + ciphertext.Length];
        envelope[0] = EnvelopeVersion;
        iv.CopyTo(envelope, 1);
        ciphertext.CopyTo(envelope, 1 + iv.Length);

        using var file = OpenAtomicFile();
        Stream? output = null;
        try
        {
            output = file.StartWrite()
                ?? throw new IOException("Secure storage could not be opened for writing.");
            output.Write(envelope);
            // AtomicFile syncs and commits the new contents, preserving the old file on failure.
            file.FinishWrite(output);
            output = null;
        }
        finally
        {
            if (output is not null)
                file.FailWrite(output);
        }

        // AtomicFile can log certain commit failures instead of throwing. Confirm persistence.
        var saved = file.ReadFully();
        if (saved is null || !saved.AsSpan().SequenceEqual(envelope))
            throw new IOException("The encrypted API key could not be persisted.");
    }

    private static (byte[] Iv, byte[] Ciphertext) Encrypt(KeyStore keyStore, byte[] plaintext)
    {
        using var key = keyStore.GetKey(KeyAlias, null) ?? GenerateKey();
        using var cipher = Cipher.GetInstance("AES/GCM/NoPadding")
            ?? throw new InvalidOperationException("Secure encryption is unavailable.");
        // Do not supply an IV during encryption: Android Keystore creates a fresh random IV.
        cipher.Init(CipherMode.EncryptMode, key);
        cipher.UpdateAAD(StoragePurpose);
        var ciphertext = cipher.DoFinal(plaintext)
            ?? throw new InvalidOperationException("Android could not encrypt the API key.");
        var iv = cipher.GetIV()
            ?? throw new InvalidOperationException("Android did not create an encryption IV.");
        return (iv, ciphertext);
    }

    private static ISecretKey GenerateKey()
    {
        using var builder = new KeyGenParameterSpec.Builder(KeyAlias, KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt);
        using var specification = builder
            .SetKeySize(256)
            .SetBlockModes(KeyProperties.BlockModeGcm)
            .SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone)
            .SetRandomizedEncryptionRequired(true)
            .SetUserAuthenticationRequired(false)
            .Build();
        using var generator = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes, KeyStoreProvider)
            ?? throw new InvalidOperationException("Android Keystore is unavailable.");
        generator.Init(specification);
        return generator.GenerateKey()
            ?? throw new InvalidOperationException("Android could not create a device encryption key.");
    }

    private static KeyStore OpenKeyStore()
    {
        var keyStore = KeyStore.GetInstance(KeyStoreProvider)
            ?? throw new InvalidOperationException("Android Keystore is unavailable.");
        try
        {
            keyStore.Load(null);
            return keyStore;
        }
        catch
        {
            keyStore.Dispose();
            throw;
        }
    }

    private AtomicFile OpenAtomicFile()
    {
        using var javaFile = new Java.IO.File(_path);
        return new AtomicFile(javaFile);
    }

    private static async Task<T> RunSerializedAsync<T>(Func<T> operation, string friendlyError)
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            // Keystore operations use system services and must not block Android's UI thread.
            return await Task.Run(operation).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is Java.Lang.Exception or IOException or
            UnauthorizedAccessException or InvalidOperationException or DecoderFallbackException)
        {
            // Avoid exposing native exception contents, paths, or key material to UI/logging.
            throw new InvalidOperationException(friendlyError);
        }
        finally
        {
            Gate.Release();
        }
    }
}
