#pragma warning disable MEAI001 // IDecisionClient is experimental

using Microsoft.Extensions.AI;
using NUnit.Framework;
using OllamaSharp;
using Shouldly;

namespace Tests.FunctionalTests;

/// <summary>
/// Contains functional tests for the <see cref="IDecisionClient"/> adapter against a local System One model.
/// </summary>
public class DecisionTests
{
	private readonly Uri _baseUri = new("http://localhost:11434");
	private readonly string _model = "nimble";

	private OllamaApiClient _ollama = null!;
	private IDecisionClient _client = null!;

	/// <summary>
	/// Initializes the clients and ensures the decision model is available.
	/// </summary>
	[SetUp]
	public async Task Setup()
	{
		_ollama = new OllamaApiClient(_baseUri);
		_client = _ollama.AsIDecisionClient(_model);

		var modelExists = (await _ollama.ListLocalModelsAsync()).Any(m => m.Name.StartsWith(_model, StringComparison.Ordinal));
		if (!modelExists)
			await _ollama.PullModelAsync(_model).ToListAsync();
	}

	/// <summary>
	/// Disposes the clients after each test.
	/// </summary>
	[TearDown]
	public void Teardown()
	{
		_client?.Dispose();
		_ollama?.Dispose();
	}

	/// <summary>
	/// Verifies that binary, choice and score questions are answered in one request.
	/// </summary>
	[Test]
	public async Task GetDecisionAsync_Answers_All_Kinds()
	{
		var request = new DecisionRequest(
		[
			new ChoiceDecisionQuestion("label",
				[new DecisionCandidate("billing", "Payments, invoices and refunds"),
				 new DecisionCandidate("bug", "Software errors and outages"),
				 new DecisionCandidate("account", "Login and profile problems")],
				"Which team should handle this support ticket?"),
			new BinaryDecisionQuestion("outage", "Does the ticket describe a service outage?"),
			new ScoreDecisionQuestion("urgency",
				[new DecisionScoreLevel("low", "Can wait a week"),
				 new DecisionScoreLevel("medium", "Should be handled today"),
				 new DecisionScoreLevel("high", "Customers are blocked right now")],
				"How urgent is this ticket?"),
		])
		{
			Contents = [new TextContent("Checkout has returned HTTP 500 for every customer since 9am. Nobody can pay.")],
		};

		var response = await _client.GetDecisionAsync(request);

		response.ModelId.ShouldNotBeNullOrEmpty();
		response.Usage!.InputTokenCount.ShouldNotBeNull().ShouldBeGreaterThan(0);
		response.Answers.Count.ShouldBe(3);

		var label = response.Answers.OfType<ChoiceDecisionAnswer>().Single();
		label.SelectedCandidateId.ShouldBe("bug");
		label.Probabilities.Select(p => p.Id).ShouldBe(["billing", "bug", "account"], ignoreOrder: true);

		response.Answers.OfType<BinaryDecisionAnswer>().Single().TrueProbability.ShouldBeGreaterThan(0.5);

		var urgency = response.Answers.OfType<ScoreDecisionAnswer>().Single();
		urgency.Score.ShouldNotBeNull().ShouldBeInRange(0d, 2d);
		urgency.Probabilities.Select(p => p.Id).ShouldBe(["low", "medium", "high"], ignoreOrder: true);
		urgency.Probabilities.MaxBy(p => p.Value)!.Id.ShouldBe("high");
	}
}
