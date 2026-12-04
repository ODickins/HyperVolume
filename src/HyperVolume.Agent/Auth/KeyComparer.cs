using System.Security.Cryptography;
using System.Text;

namespace HyperVolume.Agent.Auth;

/// <summary>Compares a presented key with a pool's key in constant time (for equal lengths), on UTF-8 bytes.</summary>
public static class KeyComparer
{
    public static bool Matches(string? presented, string? expected)
    {
        if (presented is null || expected is null)
        {
            return false;
        }

        // FixedTimeEquals returns false straight away for different lengths; every key the agent issues has the same length.
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(presented), Encoding.UTF8.GetBytes(expected));
    }
}
