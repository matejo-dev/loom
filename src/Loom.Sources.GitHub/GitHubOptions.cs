namespace Loom.Sources.GitHub;

/// <summary>
/// One GitHub owner loom reads: an organisation or a user account, and the token
/// that reaches its repositories. A fine-grained token has a single resource owner, so each owner has its own token.
/// </summary>
/// <param name="Owner">The organisation or user account, as configured in <c>Sources:GitHub:Organizations</c>.</param>
/// <param name="Token">The token, <c>GitHubTokens:{owner}</c> in <c>secrets.json</c>; null when it is missing.</param>
public sealed record GitHubOptions(string Owner, string? Token)
{
    // The token stays out of logs and messages that print the options.
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("Owner = ").Append(Owner)
            .Append(", Token = ").Append(string.IsNullOrEmpty(Token) ? "(none)" : "***");
        return true;
    }
}
