using System.Security.Cryptography;
using System.Text;

namespace ChordDesk.Core.Identity;

/// <summary>
/// Song identity rules: an embedded {meta: chorddesk_id} wins, then a GUID
/// file name, then a deterministic RFC 4122 UUIDv5 of the normalized,
/// case-insensitive file name under a fixed app namespace.
/// </summary>
public static class SongIdentity
{
    /// <summary>
    /// Fixed UUIDv5 namespace for file-name-derived IDs. Changing this value
    /// would re-id every externally added sheet; never change it.
    /// </summary>
    public static readonly Guid FileNameNamespace = new("a24f3e6b-5c8d-4e1a-9b2c-7d5f3a8e1c64");

    /// <summary>Derive the stable ID for a file name such as "My Song.cho".</summary>
    public static Guid FromFileName(string fileName)
    {
        var name = Path.GetFileNameWithoutExtension(fileName);
        if (Guid.TryParse(name, out var fileNameId))
            return fileNameId;
        return CreateVersion5(FileNameNamespace, NormalizeName(name));
    }

    /// <summary>Normalized, case-insensitive name used for deterministic IDs and alias detection.</summary>
    public static string NormalizeName(string nameWithoutExtension) =>
        nameWithoutExtension.Trim().Normalize(NormalizationForm.FormC).ToLowerInvariant();

    /// <summary>RFC 4122 UUID version 5 (SHA-1, network byte order).</summary>
    public static Guid CreateVersion5(Guid namespaceId, string name)
    {
        var namespaceBytes = namespaceId.ToByteArray();
        ToNetworkOrder(namespaceBytes);

        var nameBytes = Encoding.UTF8.GetBytes(name);
        var input = new byte[namespaceBytes.Length + nameBytes.Length];
        Buffer.BlockCopy(namespaceBytes, 0, input, 0, namespaceBytes.Length);
        Buffer.BlockCopy(nameBytes, 0, input, namespaceBytes.Length, nameBytes.Length);

        var hash = SHA1.HashData(input);
        var uuid = new byte[16];
        Buffer.BlockCopy(hash, 0, uuid, 0, 16);

        uuid[6] = (byte)((uuid[6] & 0x0F) | 0x50); // version 5
        uuid[8] = (byte)((uuid[8] & 0x3F) | 0x80); // variant 10xx

        ToNetworkOrder(uuid); // Guid byte order is little-endian for the first three fields
        return new Guid(uuid);
    }

    private static void ToNetworkOrder(byte[] bytes)
    {
        Array.Reverse(bytes, 0, 4);
        (bytes[4], bytes[5]) = (bytes[5], bytes[4]);
        (bytes[6], bytes[7]) = (bytes[7], bytes[6]);
    }
}
