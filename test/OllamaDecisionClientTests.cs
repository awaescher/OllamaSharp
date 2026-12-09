#pragma warning disable MEAI001 // IDecisionClient is experimental

using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using NUnit.Framework;
using OllamaSharp;
using OllamaSharp.Models;
using Shouldly;

namespace Tests;

/// <summary>
/// Tests the <see cref="IDecisionClient"/> adapter returned by <see cref="OllamaDecisionClientExtensions.AsIDecisionClient"/>.
/// </summary>
public class OllamaDecisionClientTests
{
	private const string CHOICE_RESPONSE = """{"model":"nimble","answers":{"label":{"type":"choice","choice":"bug","probabilities":{"billing":0.02,"bug":0.97,"account":0.01},"confidence":0.89}},"usage":{"input_tokens":174,"output_tokens":1}}""";

	private CapturingHandler _handler = null!;
	private OllamaApiClient _ollama = null!;
	private IDecisionClient _client = null!;

	[SetUp]
	public void SetUp()
	{
		_handler = new CapturingHandler();
		_ollama = new OllamaApiClient(new HttpClient(_handler) { BaseAddress = new Uri("http://localhost:11434") }, "default-model");
		_client = _ollama.AsIDecisionClient("nimble");
	}

	[TearDown]
	public void TearDown()
	{
		_client.Dispose();
		_ollama.Dispose();
		_handler.Dispose();
	}

	private static ChoiceDecisionQuestion LabelQuestion() =>
		new("label",
			[new DecisionCandidate("billing", "Payments and refunds"),
			 new DecisionCandidate("bug", "Software errors"),
			 new DecisionCandidate("account", "Login and profile")],
			"Which label fits this ticket?");

	private static DecisionRequest TextRequest(params DecisionQuestion[] questions) =>
		new(questions) { Contents = [new TextContent("Our checkout has returned 500 errors since 9am.")] };

	public class Metadata : OllamaDecisionClientTests
	{
		[Test]
		public void Reports_Provider_Uri_Model_And_Kinds()
		{
			var metadata = _client.GetService<DecisionClientMetadata>().ShouldNotBeNull();
			metadata.ProviderName.ShouldBe("ollama");
			metadata.ProviderUri.ShouldBe(new Uri("http://localhost:11434"));
			metadata.DefaultModelId.ShouldBe("nimble");
			metadata.SupportedKinds.ShouldBe([DecisionKind.Binary, DecisionKind.Choice, DecisionKind.Score], ignoreOrder: true);
		}

		[Test]
		public void Falls_Back_To_SelectedModel()
		{
			_ollama.AsIDecisionClient().GetService<DecisionClientMetadata>()!.DefaultModelId.ShouldBe("default-model");
		}

		[Test]
		public void Exposes_Inner_Client_And_Self_But_Not_Keyed_Services()
		{
			_client.GetService<IOllamaApiClient>().ShouldBeSameAs(_ollama);
			_client.GetService<IDecisionClient>().ShouldBeSameAs(_client);
			_client.GetService(typeof(DecisionClientMetadata), "key").ShouldBeNull();
			_client.GetService<string>().ShouldBeNull();
		}

		[Test]
		public void Dispose_Does_Not_Dispose_Inner_Client()
		{
			_client.Dispose();
			_ollama.Uri.ShouldNotBeNull();
		}
	}

	public class RequestMapping : OllamaDecisionClientTests
	{
		[Test]
		public async Task Maps_Choice_Question_And_Text_Contents()
		{
			_handler.ResponseJson = CHOICE_RESPONSE;

			await _client.GetDecisionAsync(TextRequest(LabelQuestion()));

			_handler.RequestUri!.AbsolutePath.ShouldBe("/v1/systemone");
			var body = _handler.RequestBody;
			body.GetProperty("model").GetString().ShouldBe("nimble");
			body.GetProperty("state").GetString().ShouldBe("Our checkout has returned 500 errors since 9am.");
			body.TryGetProperty("images", out _).ShouldBeFalse();
			var question = body.GetProperty("questions").GetProperty("label");
			question.GetProperty("type").GetString().ShouldBe("choice");
			question.GetProperty("instructions").GetString().ShouldBe("Which label fits this ticket?");
			question.GetProperty("criteria").GetProperty("billing").GetString().ShouldBe("Payments and refunds");
			question.GetProperty("criteria").GetProperty("account").GetString().ShouldBe("Login and profile");
		}

		[Test]
		public async Task Maps_Binary_And_Score_Questions()
		{
			_handler.ResponseJson = """{"model":"nimble","answers":{},"usage":{"input_tokens":1,"output_tokens":1}}""";

			await _client.GetDecisionAsync(TextRequest(
				new BinaryDecisionQuestion("refund", "Is a refund requested?", trueDescription: "Asks for money back", falseDescription: "No refund"),
				new ScoreDecisionQuestion("urgency",
					[new DecisionScoreLevel("low", "Can wait"), new DecisionScoreLevel("high", "Now")], "How urgent?")));

			var questions = _handler.RequestBody.GetProperty("questions");
			var refund = questions.GetProperty("refund");
			refund.GetProperty("type").GetString().ShouldBe("noul");
			refund.GetProperty("criteria").GetProperty("true").GetString().ShouldBe("Asks for money back");
			refund.GetProperty("criteria").GetProperty("false").GetString().ShouldBe("No refund");
			var urgency = questions.GetProperty("urgency");
			urgency.GetProperty("type").GetString().ShouldBe("score");
			urgency.GetProperty("criteria").EnumerateArray().Select(e => e.GetString()).ShouldBe(["Can wait", "Now"]);
		}

		[Test]
		public async Task Options_ModelId_Overrides_Default()
		{
			_handler.ResponseJson = CHOICE_RESPONSE;

			await _client.GetDecisionAsync(TextRequest(LabelQuestion()), new DecisionOptions { ModelId = "clef-flash" });

			_handler.RequestBody.GetProperty("model").GetString().ShouldBe("clef-flash");
		}

		[Test]
		public async Task RawRepresentationFactory_Seeds_Native_Request()
		{
			_handler.ResponseJson = CHOICE_RESPONSE;
			var options = new DecisionOptions
			{
				ModelId = "ignored",
				RawRepresentationFactory = _ => new SystemOneRequest { Model = "raw-model", KeepAlive = "5m" },
			};

			await _client.GetDecisionAsync(TextRequest(LabelQuestion()), options);

			_handler.RequestBody.GetProperty("model").GetString().ShouldBe("raw-model");
			_handler.RequestBody.GetProperty("keep_alive").GetString().ShouldBe("5m");
		}

		[Test]
		public async Task Sends_Json_Object_State_As_Object()
		{
			_handler.ResponseJson = CHOICE_RESPONSE;
			var request = new DecisionRequest([LabelQuestion()]) { State = JsonDocument.Parse("""{"ticket":"500 errors"}""").RootElement };

			await _client.GetDecisionAsync(request);

			_handler.RequestBody.GetProperty("state").GetProperty("ticket").GetString().ShouldBe("500 errors");
		}

		[Test]
		public async Task Sends_Json_String_State_As_String()
		{
			_handler.ResponseJson = CHOICE_RESPONSE;
			var request = new DecisionRequest([LabelQuestion()]) { State = JsonDocument.Parse("\"plain text\"").RootElement };

			await _client.GetDecisionAsync(request);

			_handler.RequestBody.GetProperty("state").GetString().ShouldBe("plain text");
		}

		[Test]
		public async Task Sends_Images_As_Base64()
		{
			_handler.ResponseJson = CHOICE_RESPONSE;
			var bytes = new byte[] { 1, 2, 3 };
			var request = new DecisionRequest([LabelQuestion()])
			{
				Contents = [new TextContent("Receipt attached"), new DataContent(bytes, "image/png")],
			};

			await _client.GetDecisionAsync(request);

			_handler.RequestBody.GetProperty("state").GetString().ShouldBe("Receipt attached");
			_handler.RequestBody.GetProperty("images").EnumerateArray().Single().GetString().ShouldBe(Convert.ToBase64String(bytes));
		}
	}

	public class UnsupportedInputs : OllamaDecisionClientTests
	{
		[Test]
		public async Task Throws_When_No_State_Or_Contents()
		{
			await Should.ThrowAsync<ArgumentException>(() => _client.GetDecisionAsync(new DecisionRequest([LabelQuestion()])));
			_handler.RequestCount.ShouldBe(0);
		}

		[Test]
		public async Task Throws_For_State_And_Text()
		{
			var request = TextRequest(LabelQuestion());
			request.State = JsonDocument.Parse("{}").RootElement;

			await Should.ThrowAsync<NotSupportedException>(() => _client.GetDecisionAsync(request));
		}

		[Test]
		public async Task Throws_For_Images_Without_Text_Or_State()
		{
			var request = new DecisionRequest([LabelQuestion()]) { Contents = [new DataContent(new byte[] { 1 }, "image/png")] };

			await Should.ThrowAsync<NotSupportedException>(() => _client.GetDecisionAsync(request));
		}

		[Test]
		public async Task Throws_For_Uri_And_Unsupported_Media()
		{
			await Should.ThrowAsync<NotSupportedException>(() => _client.GetDecisionAsync(new DecisionRequest([LabelQuestion()])
			{
				Contents = [new TextContent("x"), new UriContent(new Uri("https://example.com/a.png"), "image/png")],
			}));
			await Should.ThrowAsync<NotSupportedException>(() => _client.GetDecisionAsync(new DecisionRequest([LabelQuestion()])
			{
				Contents = [new TextContent("x"), new DataContent(new byte[] { 1 }, "application/pdf")],
			}));
			_handler.RequestCount.ShouldBe(0);
		}

		[Test]
		public async Task Throws_For_Missing_Or_NonText_Instructions()
		{
			await Should.ThrowAsync<NotSupportedException>(() => _client.GetDecisionAsync(TextRequest(
				new ChoiceDecisionQuestion("label", [new DecisionCandidate("bug", "Software errors"), new DecisionCandidate("billing", "Payments")]))));
			await Should.ThrowAsync<NotSupportedException>(() => _client.GetDecisionAsync(TextRequest(
				new BinaryDecisionQuestion("refund", [new DataContent(new byte[] { 1 }, "image/png")]))));
			_handler.RequestCount.ShouldBe(0);
		}
	}

	public class ResponseMapping : OllamaDecisionClientTests
	{
		[Test]
		public async Task Maps_Choice_Answer_Usage_And_Raw_Representations()
		{
			_handler.ResponseJson = CHOICE_RESPONSE;

			var response = await _client.GetDecisionAsync(TextRequest(LabelQuestion()));

			response.ModelId.ShouldBe("nimble");
			response.Usage!.InputTokenCount.ShouldBe(174);
			response.Usage.OutputTokenCount.ShouldBe(1);
			response.Usage.TotalTokenCount.ShouldBe(175);
			response.RawRepresentation.ShouldBeOfType<SystemOneResponse>();
			var answer = response.Answers.Single().ShouldBeOfType<ChoiceDecisionAnswer>();
			answer.SelectedCandidateId.ShouldBe("bug");
			answer.Probabilities.Select(p => p.Id).ShouldBe(["billing", "bug", "account"]);
			answer.Probabilities.Single(p => p.Id == "bug").Value.ShouldBe(0.97);
			answer.AdditionalProperties!["confidence"].ShouldBe(0.89);
			answer.RawRepresentation.ShouldBeOfType<SystemOneChoiceAnswer>();
		}

		[Test]
		public async Task Maps_Binary_Answer()
		{
			_handler.ResponseJson = """{"model":"nimble","answers":{"refund":{"type":"noul","noul":0.25}},"usage":{"input_tokens":1,"output_tokens":1}}""";

			var response = await _client.GetDecisionAsync(TextRequest(new BinaryDecisionQuestion("refund", "Refund?")));

			response.Answers.Single().ShouldBeOfType<BinaryDecisionAnswer>().TrueProbability.ShouldBe(0.25);
		}

		[Test]
		public async Task Maps_Score_Indexes_To_Level_Ids_And_Clamps()
		{
			_handler.ResponseJson = """{"model":"nimble","answers":{"urgency":{"type":"score","score":2.0000001,"legend":{"0":"Can wait","1":"Soon","2":"Now"},"probabilities":{"0":0.1,"1":0.2,"2":0.7},"confidence":0.6}},"usage":{"input_tokens":1,"output_tokens":1}}""";

			var response = await _client.GetDecisionAsync(TextRequest(new ScoreDecisionQuestion("urgency",
				[new DecisionScoreLevel("low", "Can wait"), new DecisionScoreLevel("medium", "Soon"), new DecisionScoreLevel("high", "Now")],
				"How urgent?")));

			var answer = response.Answers.Single().ShouldBeOfType<ScoreDecisionAnswer>();
			answer.Score.ShouldBe(2d);
			answer.Probabilities.Select(p => p.Id).ShouldBe(["low", "medium", "high"]);
			answer.AdditionalProperties!["confidence"].ShouldBe(0.6);
		}

		[Test]
		public async Task Missing_Answer_Becomes_Unanswered_And_Extras_Are_Ignored()
		{
			_handler.ResponseJson = """{"model":"nimble","answers":{"other":{"type":"noul","noul":0.5}},"usage":{"input_tokens":1,"output_tokens":1}}""";

			var response = await _client.GetDecisionAsync(TextRequest(LabelQuestion()));

			var answer = response.Answers.Single().ShouldBeOfType<UnansweredDecisionAnswer>();
			answer.QuestionId.ShouldBe("label");
			answer.Kind.ShouldBe(DecisionKind.Choice);
		}

		[Test]
		public async Task Throws_On_Kind_Mismatch()
		{
			_handler.ResponseJson = """{"model":"nimble","answers":{"label":{"type":"noul","noul":0.5}},"usage":{"input_tokens":1,"output_tokens":1}}""";

			await Should.ThrowAsync<InvalidOperationException>(() => _client.GetDecisionAsync(TextRequest(LabelQuestion())));
		}

		[Test]
		public async Task Throws_On_Unknown_Score_Level()
		{
			_handler.ResponseJson = """{"model":"nimble","answers":{"urgency":{"type":"score","score":1,"probabilities":{"5":1.0},"confidence":1}},"usage":{"input_tokens":1,"output_tokens":1}}""";

			await Should.ThrowAsync<InvalidOperationException>(() => _client.GetDecisionAsync(TextRequest(new ScoreDecisionQuestion("urgency",
				[new DecisionScoreLevel("low", "Can wait"), new DecisionScoreLevel("high", "Now")], "How urgent?"))));
		}
	}

	private sealed class CapturingHandler : HttpMessageHandler
	{
		public string ResponseJson { get; set; } = "{}";

		public Uri? RequestUri { get; private set; }

		public JsonElement RequestBody { get; private set; }

		public int RequestCount { get; private set; }

		protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			RequestCount++;
			RequestUri = request.RequestUri;
			if (request.Content is not null)
				RequestBody = JsonDocument.Parse(await request.Content.ReadAsStringAsync()).RootElement.Clone();

			return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ResponseJson, Encoding.UTF8, "application/json") };
		}
	}
}
