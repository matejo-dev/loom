using System.Security.Cryptography;
using System.Text;

namespace Loom.Core.Intake;

/// <summary>What is computed from the text of an excerpt.</summary>
internal static class ExcerptText
{
    internal static string ContentHash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
