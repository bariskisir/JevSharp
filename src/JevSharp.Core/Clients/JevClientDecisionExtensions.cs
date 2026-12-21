using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.AI;

namespace JevSharp.Core.Clients;

/// <summary>Exposes JevSharp clients through the Microsoft.Extensions.AI decision abstraction.</summary>
[Experimental("MEAI001")]
public static class JevClientDecisionExtensions
{
    /// <summary>Exposes a JevSharp client as a Microsoft.Extensions.AI <see cref="IDecisionClient"/>.</summary>
    /// <param name="client">The JevSharp client. The caller keeps ownership of it; disposing the returned client does not dispose it.</param>
    /// <param name="defaultModel">The model used when <see cref="DecisionOptions.ModelId"/> is not set. When both are null, the client's configured model is used.</param>
    /// <returns>A decision client that evaluates every request through <paramref name="client"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="client"/> is null.</exception>
    public static IDecisionClient AsIDecisionClient(this IJevClient client, string? defaultModel = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        return new JevDecisionClient(client, defaultModel);
    }
}
