namespace Mkt.Sync.Core.Connections;

public sealed class ConnectionTarget
{
    public required string AccountId { get; init; }
    public required string AccountName { get; init; }
    public required string AccountStatus { get; init; }
    public required string Platform { get; init; }
    public required string Target { get; init; }
    public string? ConnectionId { get; init; }
    public string? CredentialError { get; init; }
    public IReadOnlyDictionary<string, string> Fields { get; init; } = new Dictionary<string, string>();

    public string? Field(string key) => Fields.TryGetValue(key, out var value) ? value : null;

    public override string ToString() => Platform + " " + AccountId;
}
