using System.Security.Cryptography;
using Doctheca.Domain.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;

namespace Doctheca.Service.InternalApi;

/// <summary>Process-local playback capabilities; independent of the application's administrative key ring.</summary>
public sealed class AudioTokens
{
    public const string Purpose = "Doctheca.InternalAudio.v2";

    // Layout of the protected payload: one version byte followed by the four identifiers
    // as raw GUID bytes.
    private const byte PayloadVersion = 2;
    private const int GuidByteLength = 16;
    private const int DocumentFileIdOffset = 1;
    private const int TreeIdOffset = DocumentFileIdOffset + GuidByteLength;
    private const int NodeIdOffset = TreeIdOffset + GuidByteLength;
    private const int AudioIdOffset = NodeIdOffset + GuidByteLength;
    private const int PayloadSize = AudioIdOffset + GuidByteLength;
    private const int MaxTokenLength = 2048;

    private readonly ITimeLimitedDataProtector _protector;
    private readonly TimeProvider _clock;
    public AudioTokens(TimeProvider clock) : this(new EphemeralDataProtectionProvider(), clock) { }
    internal AudioTokens(IDataProtectionProvider provider, TimeProvider clock)
    { _protector = provider.CreateProtector(Purpose).ToTimeLimitedDataProtector(); _clock = clock; }

    public string Create(InternalAudioBinding binding, DateTimeOffset expiry)
    {
        var payload = new byte[PayloadSize];
        payload[0] = PayloadVersion;
        binding.DocumentFileId.TryWriteBytes(payload.AsSpan(DocumentFileIdOffset, GuidByteLength));
        binding.TreeId.TryWriteBytes(payload.AsSpan(TreeIdOffset, GuidByteLength));
        binding.NodeId.TryWriteBytes(payload.AsSpan(NodeIdOffset, GuidByteLength));
        binding.AudioId.TryWriteBytes(payload.AsSpan(AudioIdOffset, GuidByteLength));
        return WebEncoders.Base64UrlEncode(_protector.Protect(payload, expiry));
    }

    public bool TryRead(string? token, Guid node, Guid audio, out InternalAudioBinding? binding)
    {
        binding = null;
        if (string.IsNullOrEmpty(token) || token.Length > MaxTokenLength) return false;
        try
        {
            var protectedBytes = WebEncoders.Base64UrlDecode(token);
            if (WebEncoders.Base64UrlEncode(protectedBytes) != token) return false;
            var bytes = _protector.Unprotect(protectedBytes, out var expiry);
            if (bytes.Length != PayloadSize || bytes[0] != PayloadVersion || expiry <= _clock.GetUtcNow()) return false;
            var value = new InternalAudioBinding(new(bytes.AsSpan(DocumentFileIdOffset, GuidByteLength)), new(bytes.AsSpan(TreeIdOffset, GuidByteLength)),
                new(bytes.AsSpan(NodeIdOffset, GuidByteLength)), new(bytes.AsSpan(AudioIdOffset, GuidByteLength)));
            if (value.NodeId != node || value.AudioId != audio) return false;
            binding = value;
            return true;
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException or ArgumentException)
        { return false; }
    }
}

public sealed record AudioSettings(bool Available, int LinkSeconds)
{
    public static AudioSettings Evaluate(DocumentAudioStorageStatus storage, int seconds) =>
        new(storage.Available, seconds);
}
