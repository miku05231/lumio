using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Lumio.Core;

/// <summary>The one key pair and self-signed certificate of this installation.</summary>
sealed class DeviceIdentity : IDisposable
{
    static readonly byte[] Entropy = "Lumio identity v1"u8.ToArray();

    public X509Certificate2 Certificate { get; }
    public string Fingerprint { get; }
    public byte[] FingerprintBytes { get; }
    public string DeviceId { get; }

    DeviceIdentity(X509Certificate2 certificate)
    {
        Certificate = certificate;
        FingerprintBytes = SHA256.HashData(certificate.RawData);
        Fingerprint = Convert.ToHexString(FingerprintBytes).ToLowerInvariant();
        DeviceId = DeviceIds.FromFingerprint(FingerprintBytes);
    }

    public static DeviceIdentity LoadOrCreate(string folder, ILog log)
    {
        var path = Path.Combine(folder, "identity.bin");
        if (File.Exists(path))
        {
            byte[]? pfx = null;
            try
            {
                pfx = ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, DataProtectionScope.CurrentUser);
                return new DeviceIdentity(Load(pfx));
            }
            catch (CryptographicException e)
            {
                log.Error("identity", "stored identity cannot be read, a new one is made; paired devices must pair again", e);
                File.Move(path, path + ".bad", true);
            }
            finally { if (pfx != null) CryptographicOperations.ZeroMemory(pfx); }
        }

        var fresh = Create();
        try
        {
            AtomicFile.Write(path, ProtectedData.Protect(fresh, Entropy, DataProtectionScope.CurrentUser));
            return new DeviceIdentity(Load(fresh));
        }
        finally { CryptographicOperations.ZeroMemory(fresh); }
    }

    static byte[] Create()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Lumio", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid("1.3.6.1.5.5.7.3.1"), new Oid("1.3.6.1.5.5.7.3.2")], false));
        // Fixed wide validity: a phone or PC with a wrong clock must still connect. Trust is by fingerprint.
        using var cert = request.CreateSelfSigned(
            new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2090, 1, 1, 0, 0, 0, TimeSpan.Zero));
        return cert.Export(X509ContentType.Pfx);
    }

    // SChannel cannot use an ephemeral key, so the default key set is needed. The file goes away on Dispose.
    static X509Certificate2 Load(byte[] pfx) => new(pfx, (string?)null, X509KeyStorageFlags.UserKeySet);

    public void Dispose() => Certificate.Dispose();
}

static class DeviceIds
{
    const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    public static string FromFingerprint(ReadOnlySpan<byte> fingerprint)
    {
        ulong v = 0;
        for (int i = 0; i < 5; i++) v = v << 8 | fingerprint[i];
        Span<char> c = stackalloc char[12];
        "LM-".CopyTo(c);
        int at = 3;
        for (int i = 0; i < 8; i++)
        {
            if (i == 4) c[at++] = '-';
            c[at++] = Alphabet[(int)(v >> 35 - 5 * i & 31)];
        }
        return new string(c);
    }

    /// <summary>Null when the text is not 64 lower-case hex digits.</summary>
    public static byte[]? ParseFingerprint(string? hex)
    {
        if (hex is not { Length: 64 }) return null;
        foreach (char c in hex) if (c is not (>= '0' and <= '9' or >= 'a' and <= 'f')) return null;
        return Convert.FromHexString(hex);
    }
}
