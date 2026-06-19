using System.Security.Cryptography;

// Signs a file's bytes with the plugin private key using ECDSA P-256 / SHA-256 in
// IeeeP1363FixedFieldConcatenation format — the EXACT format the launcher verifies with so sign and
// verify cannot drift. The private key (PKCS#8 PEM) comes from the PLUGIN_SIGNING_KEY environment
// variable; it never touches source.
//
// Usage: dotnet run --project tools/PluginSign -- <input-file> <output-sig-file>
//
// Sign the literal bytes as they exist on disk — the caller must pass the same bytes it will distribute
// (no re-serialize on either side). Fails with a non-zero exit on a missing or unusable key.

if (args.Length != 2)
{
    Console.Error.WriteLine("Usage: PluginSign <input-file> <output-sig-file>");
    return 1;
}

var inputPath = args[0];
var outputPath = args[1];

var rawKey = Environment.GetEnvironmentVariable("PLUGIN_SIGNING_KEY");
if (string.IsNullOrWhiteSpace(rawKey))
{
    Console.Error.WriteLine("PLUGIN_SIGNING_KEY environment variable is not set or is empty.");
    return 1;
}

byte[] fileBytes;
try
{
    fileBytes = await File.ReadAllBytesAsync(inputPath);
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Could not read input file '{inputPath}': {ex.Message}");
    return 1;
}

byte[] signature;
try
{
    signature = PluginSigner.Sign(fileBytes, rawKey);
}
catch (CryptographicException ex)
{
    Console.Error.WriteLine($"Signing failed: {ex.Message}");
    return 1;
}

try
{
    await File.WriteAllBytesAsync(outputPath, signature);
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Could not write signature to '{outputPath}': {ex.Message}");
    return 1;
}

Console.WriteLine($"Signed '{inputPath}' -> '{outputPath}' ({signature.Length} bytes).");
return 0;

/// <summary>Signs plugin bytes with ECDSA P-256 / SHA-256,
/// using IeeeP1363FixedFieldConcatenation — the exact format the launcher verifies with.
/// Mirrors ManifestMiner's ManifestSigner (same NormalizeKey fallback for base64-encoded PEM secrets).
/// </summary>
internal static class PluginSigner
{
    public static byte[] Sign(ReadOnlySpan<byte> fileBytes, string privateKeyPem)
    {
        using var ecdsa = ECDsa.Create();
        try
        {
            ecdsa.ImportFromPem(NormalizeKey(privateKeyPem));
        }
        catch (ArgumentException ex)
        {
            // No recognized PEM label / multiple keys / encrypted key — a bad PLUGIN_SIGNING_KEY.
            // Normalize to CryptographicException so the caller gets one failure type regardless of
            // whether the body is malformed (CryptographicException) or the envelope is (ArgumentException).
            throw new CryptographicException(
                "Could not import a private key from PLUGIN_SIGNING_KEY (expected an unencrypted PKCS#8 PEM, or that PEM base64-encoded).", ex);
        }

        // IeeeP1363FixedFieldConcatenation = the same DSASignatureFormat the launcher's
        // ManifestSignature.Format uses. Inlined here so there is no dependency on ModManager.Core.
        return ecdsa.SignData(fileBytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    // CI secrets routinely mangle a multi-line PEM's newlines. Accept either a raw PEM or a
    // base64-encoded PEM (a single-line secret is newline-proof). Anything else is returned
    // unchanged so ImportFromPem reports the clear error.
    private static string NormalizeKey(string privateKeyPem)
    {
        var trimmed = (privateKeyPem ?? string.Empty).Trim();
        if (trimmed.Contains("-----BEGIN", StringComparison.Ordinal))
            return trimmed; // already a PEM (multi-line)

        try
        {
            var decoded = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(trimmed));
            if (decoded.Contains("-----BEGIN", StringComparison.Ordinal))
                return decoded; // it was a base64-encoded PEM
        }
        catch (FormatException) { /* not base64 — fall through */ }

        return trimmed;
    }
}
