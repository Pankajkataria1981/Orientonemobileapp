using System.ComponentModel.DataAnnotations;

namespace Orient.ArchiveAgent;

/// <summary>Configuration for the office archive agent (section "Agent").</summary>
public sealed class AgentOptions
{
    public const string Section = "Agent";

    /// <summary>Base URL of the OrientOne API, e.g. https://orientone.orientfashions.com (always HTTPS).</summary>
    [Required] public string ServerBaseUrl { get; set; } = "";

    /// <summary>The archive agent API key (plaintext). Its SHA-256 hash is what the server stores in ArchiveAgent:ApiKeyHash.</summary>
    [Required] public string ApiKey { get; set; } = "";

    /// <summary>Local folder that holds the permanent archive, mirroring the server's evidence layout. Append-only; never deleted.</summary>
    [Required] public string ArchiveRoot { get; set; } = "";

    /// <summary>Identifier recorded against each confirmation, e.g. "office-pc-01".</summary>
    public string AgentId { get; set; } = Environment.MachineName;

    public int PollIntervalSeconds { get; set; } = 300;
    public int PageSize { get; set; } = 500;
    /// <summary>Confirmations are posted in batches of this size.</summary>
    public int ConfirmBatchSize { get; set; } = 200;
}
