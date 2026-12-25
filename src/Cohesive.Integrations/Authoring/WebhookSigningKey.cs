using System.Security.Cryptography;

namespace Cohesive.Integrations.Authoring;

/// <summary>Per-recipient HMAC-SHA256 credential for a webhook sender. Only the label is public.</summary>
public sealed class WebhookSigningKey
{
    readonly byte[] secret;

    /// <summary>Copy the credential into an immutable binding for the lifetime of the sender.</summary>
    /// <param name="keyId">A case-sensitive ASCII token of up to 128 letters, digits, dots, dashes or underscores.</param>
    /// <param name="secret">32 bytes of key material provided by the deployment.</param>
    /// <exception cref="ArgumentException">The label is unsafe or the key has the wrong size.</exception>
    public WebhookSigningKey(string keyId, ReadOnlySpan<byte> secret)
    {
        ArgumentException.ThrowIfNullOrEmpty(keyId);
        if (keyId.Length > 128 || keyId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_')))
            throw new ArgumentException("Invalid webhook key identifier.", nameof(keyId));
        if (secret.Length != 32)
            throw new ArgumentException("A webhook key must contain 32 bytes.", nameof(secret));
        KeyId = keyId;
        this.secret = secret.ToArray();
    }

    /// <summary>Public label scoped to the recipient.</summary>
    public string KeyId { get; }

    internal void Sign(HttpRequestMessage request, ReadOnlySpan<byte> body)
    {
        Span<byte> tag = stackalloc byte[HMACSHA256.HashSizeInBytes];
        HMACSHA256.HashData(secret, body, tag);
        request.Headers.Add("X-Webhook-Key-Id", KeyId);
        request.Headers.Add("X-Webhook-Signature", "v1=" + Convert.ToHexStringLower(tag));
    }
}
