using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OllamaSharp.Models;

#pragma warning disable MEAI001 // IDecisionClient is experimental

namespace OllamaSharp.MicrosoftAi;

/// <summary>
/// An <see cref="IDecisionClient"/> over the Ollama System One endpoint (<c>/v1/systemone</c>) of an <see cref="IOllamaApiClient"/>.
/// </summary>
[Experimental(DECISIONS_DIAGNOSTIC_ID)]
internal sealed class OllamaDecisionClient : IDecisionClient
{
	/// <summary>The diagnostic ID of the experimental Microsoft.Extensions.AI decision APIs.</summary>
	internal const string DECISIONS_DIAGNOSTIC_ID = "MEAI001";

	/// <summary>The key into <see cref="DecisionAnswer.AdditionalProperties"/> used to report the native confidence.</summary>
	internal const string CONFIDENCE_KEY = "confidence";

	private static readonly string[] _supportedMediaTypes = ["image/png", "image/jpeg", "image/webp", "audio/wav", "audio/x-wav", "audio/wave"];

	private readonly IOllamaApiClient _client;
	private readonly string? _defaultModelId;
	private readonly DecisionClientMetadata _metadata;

	/// <summary>
	/// Initializes a new instance of the <see cref="OllamaDecisionClient"/> class.
	/// </summary>
	/// <param name="client">The Ollama client to send requests with.</param>
	/// <param name="defaultModelId">The model to use when none is specified in options.</param>
	public OllamaDecisionClient(IOllamaApiClient client, string? defaultModelId)
	{
		_client = client ?? throw new ArgumentNullException(nameof(client));
		_defaultModelId = defaultModelId;
		_metadata = new("ollama", client.Uri, defaultModelId ?? NullIfEmpty(client.SelectedModel), [DecisionKind.Binary, DecisionKind.Choice, DecisionKind.Score]);
	}

	/// <inheritdoc />
	public async Task<DecisionResponse> GetDecisionAsync(DecisionRequest request, DecisionOptions? options = null, CancellationToken cancellationToken = default)
	{
		if (request is null)
			throw new ArgumentNullException(nameof(request));

		if (request.State is null && request.Contents.Count == 0)
			throw new ArgumentException("The decision request must provide state, contents, or both.", nameof(request));

		var ollamaRequest = ToOllamaRequest(request, options);
		var response = await _client.SystemOneAsync(ollamaRequest, cancellationToken).ConfigureAwait(false);
		return FromOllamaResponse(request, response);
	}

	/// <inheritdoc />
	public object? GetService(Type serviceType, object? serviceKey = null)
	{
		if (serviceType is null)
			throw new ArgumentNullException(nameof(serviceType));

		return
			serviceKey is not null ? null :
			serviceType == typeof(DecisionClientMetadata) ? _metadata :
			serviceType.IsInstanceOfType(_client) ? _client :
			serviceType.IsInstanceOfType(this) ? this :
			null;
	}

	/// <inheritdoc />
	void IDisposable.Dispose()
	{
		// The underlying client is owned by the caller.
	}

	private SystemOneRequest ToOllamaRequest(DecisionRequest request, DecisionOptions? options)
	{
		var result = options?.RawRepresentationFactory?.Invoke(this) as SystemOneRequest ?? new SystemOneRequest();

		if (string.IsNullOrEmpty(result.Model))
			result.Model = options?.ModelId ?? _defaultModelId ?? string.Empty; // empty falls back to IOllamaApiClient.SelectedModel

		StringBuilder? text = null;
		List<string>? images = null;
		foreach (var content in request.Contents)
		{
			switch (content)
			{
				case TextContent textContent:
					(text ??= new()).Append(textContent.Text);
					break;

				case DataContent data when IsSupportedMediaType(data.MediaType):
					(images ??= []).Add(data.Base64Data.ToString());
					break;

				default:
					throw new NotSupportedException(
						$"Content of type '{content.GetType().Name}'{(content is DataContent d ? $" with media type '{d.MediaType}'" : "")} is not supported " +
						"as a decision input by Ollama. Use text, or inline PNG, JPEG or WebP image data (or WAV audio for audio models).");
			}
		}

		if (request.State is JsonElement state)
		{
			if (text is not null)
				throw new NotSupportedException("Ollama accepts a single state. Put the text into the JSON state, or send text contents without state.");

			result.State = state.ValueKind switch
			{
				JsonValueKind.String => state.GetString()!,
				JsonValueKind.Object or JsonValueKind.Array => state,
				_ => state.GetRawText(),
			};
		}
		else if (text is not null)
		{
			result.State = text.ToString();
		}
		else
		{
			throw new NotSupportedException("Ollama requires text or JSON state alongside images.");
		}

		if (images is not null)
			result.Images = images;

		result.Questions = new(StringComparer.Ordinal);
		foreach (var question in request.Questions)
			result.Questions[question.Id] = ToOllamaQuestion(question);

		return result;
	}

	private static bool IsSupportedMediaType(string mediaType)
	{
		foreach (var supported in _supportedMediaTypes)
		{
			if (string.Equals(supported, mediaType, StringComparison.OrdinalIgnoreCase))
				return true;
		}

		return false;
	}

	private static SystemOneQuestion ToOllamaQuestion(DecisionQuestion question)
	{
		if (question.Instructions.Count == 0)
			throw new NotSupportedException($"Ollama requires instructions for every question, but question '{question.Id}' has none.");

		var instructions = ToText(question.Instructions, "question instructions");

		switch (question)
		{
			case BinaryDecisionQuestion binary:
				return new SystemOneNoulQuestion
				{
					Instructions = instructions,
					Criteria = binary.TrueDescription is null && binary.FalseDescription is null
						? null
						: new SystemOneNoulCriteria
						{
							No = binary.FalseDescription is null ? null : ToText(binary.FalseDescription, "binary outcome descriptions"),
							Yes = binary.TrueDescription is null ? null : ToText(binary.TrueDescription, "binary outcome descriptions"),
						},
				};

			case ChoiceDecisionQuestion choice:
				var criteria = new Dictionary<string, string?>(StringComparer.Ordinal);
				foreach (var candidate in choice.Candidates)
					criteria[candidate.Id] = ToText(candidate.Description, "candidate descriptions");

				return new SystemOneChoiceQuestion { Instructions = instructions, Criteria = criteria };

			case ScoreDecisionQuestion score:
				// Ollama scores against descriptions ordered from lowest to highest and keys its answers by index.
				var levels = new List<string>(score.Levels.Count);
				foreach (var level in score.Levels)
					levels.Add(ToText(level.Description, "score level descriptions"));

				return new SystemOneScoreQuestion { Instructions = instructions, Criteria = levels };

			default:
				throw new NotSupportedException($"Decision questions of type '{question.GetType().Name}' are not supported by Ollama.");
		}
	}

	private static string ToText(IList<AIContent> contents, string usage)
	{
		if (contents.Count == 1 && contents[0] is TextContent single)
			return single.Text;

		var builder = new StringBuilder();
		foreach (var content in contents)
		{
			if (content is not TextContent text)
				throw new NotSupportedException($"Content of type '{content.GetType().Name}' is not supported in {usage} by Ollama, which accepts only text.");

			builder.Append(text.Text);
		}

		return builder.ToString();
	}

	/// <remarks>
	/// Answers are correlated to questions by name. Answers the server did not return become <see cref="UnansweredDecisionAnswer"/>,
	/// and answers for questions that were not asked are ignored. Distributions are passed through in reported order.
	/// </remarks>
	private static DecisionResponse FromOllamaResponse(DecisionRequest request, SystemOneResponse response)
	{
		var nativeAnswers = response.Answers ?? [];
		var answers = new List<DecisionAnswer>(request.Questions.Count);

		foreach (var question in request.Questions)
		{
			if (!nativeAnswers.TryGetValue(question.Id, out var native) || native is null)
			{
				answers.Add(new UnansweredDecisionAnswer(question.Id, question.Kind));
				continue;
			}

			DecisionAnswer answer;
			try
			{
				answer = (question, native) switch
				{
					(BinaryDecisionQuestion, SystemOneNoulAnswer noul) => new BinaryDecisionAnswer(question.Id, noul.Noul),
					(ChoiceDecisionQuestion, SystemOneChoiceAnswer choice) => FromChoiceAnswer(question.Id, choice),
					(ScoreDecisionQuestion score, SystemOneScoreAnswer scoreAnswer) => FromScoreAnswer(score, scoreAnswer),
					_ => throw new InvalidOperationException($"The Ollama decision answer for question '{question.Id}' does not match the question kind."),
				};
			}
			catch (ArgumentException ex)
			{
				throw new InvalidOperationException($"The Ollama decision answer for question '{question.Id}' is invalid: {ex.Message}", ex);
			}

			answer.RawRepresentation = native;
			answers.Add(answer);
		}

		return new DecisionResponse(answers)
		{
			ModelId = response.Model,
			Usage = response.Usage is { } usage
				? new UsageDetails
				{
					InputTokenCount = usage.InputTokens,
					OutputTokenCount = usage.OutputTokens,
					TotalTokenCount = (long)usage.InputTokens + usage.OutputTokens,
				}
				: null,
			RawRepresentation = response,
		};
	}

	private static ChoiceDecisionAnswer FromChoiceAnswer(string questionId, SystemOneChoiceAnswer answer)
	{
		if (string.IsNullOrEmpty(answer.Choice))
			throw new InvalidOperationException($"The Ollama decision answer for question '{questionId}' has no choice.");

		var probabilities = new List<DecisionProbability>();
		foreach (var probability in answer.Probabilities ?? [])
			probabilities.Add(new DecisionProbability(probability.Key, probability.Value));

		return new ChoiceDecisionAnswer(questionId, answer.Choice, probabilities)
		{
			AdditionalProperties = new() { [CONFIDENCE_KEY] = answer.Confidence },
		};
	}

	private static ScoreDecisionAnswer FromScoreAnswer(ScoreDecisionQuestion question, SystemOneScoreAnswer answer)
	{
		var probabilities = new List<DecisionProbability>();
		foreach (var probability in answer.Probabilities ?? [])
		{
			if (!int.TryParse(probability.Key, NumberStyles.None, CultureInfo.InvariantCulture, out var index) || index >= question.Levels.Count)
				throw new InvalidOperationException($"The Ollama decision answer for question '{question.Id}' reports an unknown level '{probability.Key}'.");

			probabilities.Add(new DecisionProbability(question.Levels[index].Id, probability.Value));
		}

		if (double.IsNaN(answer.Score) || double.IsInfinity(answer.Score))
			throw new InvalidOperationException($"The Ollama decision answer for question '{question.Id}' contains a non-finite score.");

		// Ollama reports the probability-weighted level index; clamp it to absorb rounding at the ends of the scale.
		var score = Math.Min(Math.Max(answer.Score, 0d), question.Levels.Count - 1);

		return new ScoreDecisionAnswer(question.Id, score, probabilities)
		{
			AdditionalProperties = new() { [CONFIDENCE_KEY] = answer.Confidence },
		};
	}

	private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
}
