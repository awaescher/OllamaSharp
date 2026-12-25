using NUnit.Framework;
using OllamaSharp.Models.Chat;
using Shouldly;

namespace Tests;

/// <summary>
/// Contains tests for the <see cref="MessageBuilder"/> class.
/// </summary>
public class MessageBuilderTests
{
	/// <summary>
	/// Tests for the <see cref="MessageBuilder.Append(ChatResponseStream?)"/> method.
	/// </summary>
	public class AppendMethod : MessageBuilderTests
	{
		/// <summary>
		/// Verifies that appended tool calls and images can be read from the builder before the message is built.
		/// </summary>
		[Test]
		public void Exposes_Appended_ToolCalls_And_Images()
		{
			var builder = new MessageBuilder();
			builder.Append(new ChatResponseStream
			{
				Message = new Message
				{
					Role = ChatRole.Assistant,
					Content = "",
					Images = ["aW1hZ2U="],
					ToolCalls = [new Message.ToolCall { Function = new Message.Function { Name = "get_current_weather" } }],
				}
			});

			builder.ToolCalls.ShouldNotBeNull().Count.ShouldBe(1);
			builder.ToolCalls.Single().Function!.Name.ShouldBe("get_current_weather");
			builder.Images.ShouldNotBeNull().ShouldBe(["aW1hZ2U="]);
		}
	}
}
