using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.AI;
using OllamaSharp.MicrosoftAi;

namespace OllamaSharp;

/// <summary>
/// Provides extension methods to use Ollama System One models as Microsoft.Extensions.AI decision clients.
/// </summary>
[Experimental(OllamaDecisionClient.DECISIONS_DIAGNOSTIC_ID, UrlFormat = "https://aka.ms/dotnet-extensions-warnings/{0}")]
public static class OllamaDecisionClientExtensions
{
	/// <summary>
	/// Gets an <see cref="IDecisionClient"/> that answers binary, choice and score questions
	/// with the Ollama System One endpoint (<c>/v1/systemone</c>).
	/// </summary>
	/// <param name="client">The Ollama client.</param>
	/// <param name="defaultModelId">
	/// The decision model (for example <c>nimble</c> or <c>clef-flash</c>) to use when <see cref="DecisionOptions.ModelId"/> is not set.
	/// When <see langword="null"/>, <see cref="IOllamaApiClient.SelectedModel"/> is used.
	/// </param>
	/// <returns>An <see cref="IDecisionClient"/> that wraps <paramref name="client"/>. Disposing it does not dispose <paramref name="client"/>.</returns>
	/// <exception cref="ArgumentNullException"><paramref name="client"/> is <see langword="null"/>.</exception>
	public static IDecisionClient AsIDecisionClient(this IOllamaApiClient client, string? defaultModelId = null)
	{
		if (client is null)
			throw new ArgumentNullException(nameof(client));

		return new OllamaDecisionClient(client, defaultModelId);
	}
}
