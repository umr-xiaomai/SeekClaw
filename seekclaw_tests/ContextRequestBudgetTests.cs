using System.Runtime.CompilerServices;
using System.Buffers.Binary;
using Microsoft.Extensions.DependencyInjection;
using SeekClaw.Runtime;
using SeekClaw.Runtime.Data;
using SeekClaw.Runtime.Sessions;
using SeekClaw.Runtime.Workspaces;
using System.Text.Json;
using System.Text.Json.Nodes;
using SeekClaw.Runtime.Agents;
using SeekClaw.Runtime.Configuration;
using SeekClaw.Runtime.Providers;

namespace SeekClaw.Tests;

public sealed class ContextRequestBudgetTests
{
    [Fact]
    public void Waterline_UsesCodexNinetyPercentTrigger_AndFortyPercentSafeTarget()
    {
        var estimate = new ContextRequestEstimate(120_000, 18_500, 1_500, 99_999, false);
        Assert.Equal(100_000, estimate.SafeInputBudget);
        Assert.Equal(100_000, estimate.TriggerLine);
        Assert.Equal(40_000, estimate.TargetLine);
        Assert.False(estimate.ShouldAutoCompact);
        Assert.True((estimate with { EstimatedInputTokens = 100_000 }).ShouldAutoCompact);
        Assert.True((estimate with { EstimatedInputTokens = 100_001 }).ExceedsSafeBudget);
        Assert.False((estimate with { EstimatedInputTokens = 100_000 }).ExceedsSafeBudget);
        Assert.False((estimate with { EstimatedInputTokens = 40_000 }).ShouldAttemptSummary(true, 30_000));
        Assert.True((estimate with { EstimatedInputTokens = 40_001 }).ShouldAttemptSummary(true, 30_000));
        Assert.False(estimate.ShouldAttemptSummary(false, 80_000, force: true));
        Assert.False(estimate.ShouldAttemptSummary(true, 999, force: true));
        Assert.True(estimate.ShouldAttemptSummary(true, 1_000, force: true));
        var rawNinety = new ContextRequestEstimate(120_000, 3_000, 1_500, 107_999, false);
        Assert.Equal(115_500, rawNinety.SafeInputBudget);
        Assert.Equal(108_000, rawNinety.TriggerLine);
        Assert.Equal(46_200, rawNinety.TargetLine);
        Assert.False(rawNinety.ShouldAutoCompact);
        Assert.True((rawNinety with { EstimatedInputTokens = 108_000 }).ShouldAutoCompact);
        Assert.Equal(91, new ContextRequestEstimate(101, 0, 0, 91, false).TriggerLine);
    }

    [Fact]
    public void Estimate_CountsSystemFullToolSchemaAndConversationIncludingCurrentInputAndImages()
    {
        var history = new ChatMessage[]
        {
            ChatMessage.User(new string('u', 80)),
            Caller("call", "browse", "{\"path\":\"index.txt\"}"),
            ChatMessage.ToolResult("call", "browse", new string('x', 400), true),
        };
        var request = Request(history);
        long Estimate(LlmRequest value) => ContextRequestBudget.Estimate(value).EstimatedInputTokens;
        var schema = new JsonObject { ["properties"] = new JsonObject { ["path"] = new string('s', 400) } };
        var tool = new ToolDefinition("browse", new string('d', 400), schema);
        var image = new ChatImageAttachment("img", "a.png", "image/png", "aGVsbG8=", 5);
        var withSystem = request with { System = new string('s', 400) };
        var withTool = withSystem with { Tools = [tool] };
        var withInput = withTool with { Messages = [.. history, ChatMessage.User(new string('i', 400))] };
        var full = withInput with { Messages = [.. history, ChatMessage.User(new string('i', 400), [image])] };

        Assert.True(Estimate(request) > Estimate(request with { Messages = [] }) + 120);
        Assert.True(Estimate(withSystem) >= Estimate(request) + 100);
        Assert.True(Estimate(withTool) >= Estimate(withSystem) + 200);
        Assert.True(Estimate(withInput) >= Estimate(withTool) + 100);
        Assert.True(Estimate(full) >= Estimate(withInput) + 1_200);
        var estimate = ContextRequestBudget.Estimate(full);
        Assert.Equal(128_000, estimate.ContextWindow);
        Assert.Equal(2_000, estimate.OutputReserve);
        Assert.Equal(1_500, estimate.SafetyMargin);
        Assert.Equal(124_500, estimate.SafeInputBudget);
    }

    [Fact]
    public void Estimate_ImageTokensUseDimensionsAndPatchCountAcrossFormats()
    {
        var baseline = ContextRequestBudget.Estimate(Request([ChatMessage.User("")])).EstimatedInputTokens;
        long Delta(ChatImageAttachment image) => ContextRequestBudget.Estimate(
            Request([ChatMessage.User("", [image])])).EstimatedInputTokens - baseline;

        Assert.Equal(4, Delta(Image(PngHeader(33, 64), "image/png")));
        Assert.Equal(45, Delta(Image(JpegHeader(257, 129), "image/jpeg")));
        Assert.Equal(300, Delta(Image(GifHeader(640, 480), "image/gif")));
        Assert.Equal(1_944, Delta(Image(WebPHeader(2304, 864, "VP8 "), "image/webp")));
        Assert.Equal(256, Delta(Image(WebPHeader(512, 512, "VP8L"), "image/webp")));
        Assert.Equal(300, Delta(Image(WebPHeader(640, 480, "VP8X"), "image/webp")));
        Assert.Equal(4, Delta(Image(PngHeader(33, 64), "image/png")));

        var toolWithImage = ContextRequestBudget.Estimate(Request([
            ChatMessage.ToolResult("call", "view", "", true, images: [Image(PngHeader(33, 64), "image/png")]),
        ])).EstimatedInputTokens;
        var toolWithoutImage = ContextRequestBudget.Estimate(Request([
            ChatMessage.ToolResult("call", "view", "", true),
        ])).EstimatedInputTokens;
        Assert.Equal(4, toolWithImage - toolWithoutImage);
    }

    [Fact]
    public void Estimate_ImageTokensCapAtPatchLimit_AndFallBackForInvalidData()
    {
        var baseline = ContextRequestBudget.Estimate(Request([ChatMessage.User("")])).EstimatedInputTokens;
        long Delta(ChatImageAttachment image) => ContextRequestBudget.Estimate(
            Request([ChatMessage.User("", [image])])).EstimatedInputTokens - baseline;

        Assert.Equal(10_000, Delta(Image(PngHeader(3201, 3201), "image/png")));
        Assert.Equal(10_000, ContextRequestBudget.EstimateImage(Image(PngHeader(3201, 3201), "image/png")));
        Assert.Equal(1_200, Delta(Image("not-base64!", "image/png")));
        Assert.Equal(1_200, Delta(Image(Convert.ToBase64String(PngHeader(33, 64)[..20]), "image/png")));
        Assert.Equal(1_200, Delta(Image(Convert.ToBase64String(PngHeader(0, 64)), "image/png")));
        Assert.Equal(1_200, Delta(Image(Convert.ToBase64String(JpegHeader(257, 0)), "image/jpeg")));
        Assert.Equal(1_200, Delta(Image(Convert.ToBase64String("GIF89a"u8.ToArray()), "image/gif")));
        Assert.Equal(1_200, Delta(Image(Convert.ToBase64String(WebPHeader(640, 480, "VP8X")[..24]), "image/webp")));
        Assert.Equal(1_200, Delta(new ChatImageAttachment("empty", "empty.png", "image/png", "", 0)));
    }

    [Fact]
    public void Anchor_DoesNotReestimatePrefixImages_AndEstimatesOnlyTheNewSuffix()
    {
        var oldImage = Image(PngHeader(64, 64), "image/png");
        var sent = Request([ChatMessage.User("old", [oldImage])]);
        var usage = new TokenUsage(900, 10) { TotalInputTokens = 900, CachedInputTokens = 100 };
        var anchor = Assert.IsType<ContextInputTokenAnchor>(ContextRequestBudget.CaptureAnchor(sent, usage));
        var newImage = Image(PngHeader(320, 320), "image/png");
        var next = sent with
        {
            Messages =
            [
                ChatMessage.User("old", [oldImage]),
                ChatMessage.Assistant("reply"),
                ChatMessage.User("next", [newImage]),
            ],
        };

        var originalLocal = ContextRequestBudget.Estimate(sent).EstimatedInputTokens;
        var nextLocal = ContextRequestBudget.Estimate(next).EstimatedInputTokens;
        var estimate = ContextRequestBudget.Estimate(next, anchor);

        Assert.True(estimate.UsedAnchor);
        Assert.Equal(900 + nextLocal - originalLocal, estimate.EstimatedInputTokens);
    }

    [Fact]
    public void CaptureUsage_ReportedInputSupersedesImageEstimate()
    {
        var request = Request([ChatMessage.User("", [Image(PngHeader(320, 320), "image/png")])]);
        var estimate = ContextRequestBudget.Estimate(request);
        Assert.True(estimate.EstimatedInputTokens > 100);

        var usage = ContextRequestBudget.CaptureUsage("model/image", request, estimate,
            new ReportedTokenUsage(TotalInputTokens: 321, OutputTokens: 12));

        Assert.Equal(333, usage.UsedTokens);
        Assert.False(usage.Estimated);
    }

    [Fact]
    public void Estimate_ModelSwitchInvalidatesAnchorAndUsesCachedDimensions()
    {
        var image = Image(PngHeader(320, 320), "image/png");
        var original = Request([ChatMessage.User("", [image])]);
        var anchor = Assert.IsType<ContextInputTokenAnchor>(
            ContextRequestBudget.CaptureAnchor(original, new TokenUsage(5_000, 10)));
        var switched = original with
        {
            Model = new ModelConfig { Id = "small-window", ContextWindow = 512, MaxOutput = 16 },
            MaxTokens = 16,
        };
        var baseline = ContextRequestBudget.Estimate(switched with { Messages = [ChatMessage.User("")] });

        var local = ContextRequestBudget.Estimate(switched);
        var estimate = ContextRequestBudget.Estimate(switched, anchor);

        Assert.False(estimate.UsedAnchor);
        Assert.Equal(local.EstimatedInputTokens, estimate.EstimatedInputTokens);
        Assert.Equal(baseline.EstimatedInputTokens + 100, local.EstimatedInputTokens);
        Assert.False(local.ExceedsSafeBudget);
    }

    [Fact]
    public async Task ImageDimensionCache_IsThreadSafeAndBounded()
    {
        var inputs = Enumerable.Range(0, 256)
            .Select(index => (Image: Image(PngHeader(32 * (index + 1), 32), "image/png"), Expected: index + 1))
            .ToArray();

        var estimates = await Task.WhenAll(inputs.Select(input => Task.Run(() =>
            ContextRequestBudget.EstimateImage(input.Image))));

        Assert.Equal(inputs.Select(input => (long)input.Expected), estimates);
        Assert.InRange(ContextImageDimensionCache.CachedCount, 1, ContextImageDimensionCache.Capacity);
    }

    [Fact]
    public void Anchor_PersistsDigestOnly_UsesCacheInclusiveUsage_AndEstimatesOnlySuffix()
    {
        const string privateText = "do not store this actual prompt";
        var sent = Request([ChatMessage.User(privateText)]);
        var usage = new TokenUsage(200, 40) { TotalInputTokens = 600, CachedInputTokens = 400 };
        var anchor = Assert.IsType<ContextInputTokenAnchor>(ContextRequestBudget.CaptureAnchor(sent, usage));
        var json = JsonSerializer.Serialize(anchor);
        Assert.DoesNotContain(privateText, json);
        anchor = Assert.IsType<ContextInputTokenAnchor>(JsonSerializer.Deserialize<ContextInputTokenAnchor>(json));
        var next = sent with { Messages = [ChatMessage.User(privateText), ChatMessage.Assistant("reply"), ChatMessage.User("next")] };
        var estimate = ContextRequestBudget.Estimate(next, anchor);
        var originalLocal = ContextRequestBudget.Estimate(sent).EstimatedInputTokens;
        var nextLocal = ContextRequestBudget.Estimate(next).EstimatedInputTokens;
        Assert.True(estimate.UsedAnchor);
        Assert.Equal(600 + nextLocal - originalLocal, estimate.EstimatedInputTokens);
        Assert.Null(ContextRequestBudget.CaptureAnchor(sent, new TokenUsage(0, 100)));
    }

    [Fact]
    public void Anchor_InvalidatesOnChangedPrefixRouteSystemToolsAndAttachmentData()
    {
        var image = new ChatImageAttachment("img", "a.png", "image/png", "aaaa", 3);
        var sent = Request([ChatMessage.User("first", [image])]) with
        {
            System = "system",
            Tools = [new ToolDefinition("read", "read a file", new JsonObject { ["type"] = "object" })],
        };
        var anchor = ContextRequestBudget.CaptureAnchor(sent, new TokenUsage(100, 20), "projection-a")!;
        foreach (var incompatible in new[]
        {
            sent with { Provider = new ProviderConfig { Id = "p", BaseUrl = "https://different.invalid" } },
            sent with { Model = new ModelConfig { Id = "different" } },
            sent with { System = "changed" },
            sent with { Tools = [sent.Tools[0] with { Parameters = new JsonObject { ["type"] = "string" } }] },
            sent with { Messages = [ChatMessage.User("changed", [image])] },
            sent with { Messages = [ChatMessage.User("first", [image with { Data = "bbbb" }])] },
            sent with { Messages = [] },
        })
        {
            var estimate = ContextRequestBudget.Estimate(incompatible, anchor, projectionKey: "projection-a");
            Assert.False(estimate.UsedAnchor);
            Assert.Equal(ContextRequestBudget.Estimate(incompatible).EstimatedInputTokens, estimate.EstimatedInputTokens);
        }
        Assert.False(ContextRequestBudget.Estimate(sent, anchor, projectionKey: "projection-b").UsedAnchor);
        Assert.False(ContextRequestBudget.Estimate(sent, anchor with { Version = -1 }, projectionKey: "projection-a").UsedAnchor);
    }

    [Fact]
    public void Fold_PreservesPairingAndCompleteRecentRounds_AndReplaysBySequenceAndDigest()
    {
        var content = new string('x', 16_000);
        var oldCaller = Caller("old-1", "read_file", "{\"limit\":12,\"path\":\"src/main.cs\",\"api_key\":\"private-token\"}");
        oldCaller.ToolCalls = [oldCaller.ToolCalls![0], new ToolCallRequest("old-2", "read_file", "{}")];
        var transcript = Entries(
            ChatMessage.User("old"), oldCaller,
            ChatMessage.ToolResult("old-1", "read_file", content, true),
            ChatMessage.ToolResult("old-2", "read_file", "small", false),
            ChatMessage.User("recent"), Caller("recent", "read_file", "{}"),
            ChatMessage.ToolResult("recent", "read_file", content, true),
            ChatMessage.User("live"), Caller("live", "read_file", "{}"),
            ChatMessage.ToolResult("live", "read_file", content, true));
        var first = ContextToolResultFolding.Project(transcript);
        var folded = first.Messages[2];
        Assert.Single(first.NewFolds);
        Assert.True(first.EstimatedTokensSaved > 3_500);
        Assert.Equal(4, first.ProtectedStartIndex);
        Assert.Same(oldCaller, first.Messages[1]);
        Assert.Equal(oldCaller.ToolCalls!.Select(call => call.Id), first.Messages.Skip(2).Take(2).Select(m => m.ToolCallId));
        Assert.Equal("read_file", folded.ToolName);
        Assert.Contains("path=src/main.cs, limit=12", folded.Text);
        Assert.Contains("16000 text chars", folded.Text);
        Assert.DoesNotContain("private-token", folded.Text);
        Assert.Equal(content, transcript[2].Message.Text);
        Assert.Same(transcript[3].Message, first.Messages[3]);
        Assert.Same(transcript[6].Message, first.Messages[6]);
        Assert.Same(transcript[9].Message, first.Messages[9]);

        var restored = JsonSerializer.Deserialize<ContextToolResultFold[]>(JsonSerializer.Serialize(first.AppliedFolds))!;
        var withSyntheticPrefix = new ContextTranscriptMessage(null, ChatMessage.User("previous checkpoint"));
        var replay = ContextToolResultFolding.Project([withSyntheticPrefix, .. transcript], restored, newSavingsTarget: 0);
        Assert.Empty(replay.NewFolds);
        Assert.Equal(folded.Text, replay.Messages[3].Text);
        var changed = transcript.ToArray();
        changed[2] = changed[2] with { Message = ChatMessage.ToolResult("old-1", "read_file", content + "!", true) };
        Assert.Empty(ContextToolResultFolding.Project(changed, restored, newSavingsTarget: 0).AppliedFolds);
    }

    [Theory]
    [InlineData("not-a-call")]
    [InlineData("a")]
    public void Fold_LeavesIncompleteOrDuplicateResultBlockAlone(string secondResultId)
    {
        var owner = Caller("a", "tool", "{}");
        owner.ToolCalls = [owner.ToolCalls![0], new ToolCallRequest("b", "tool", "{}")];
        var transcript = Entries(ChatMessage.User("old"), owner,
            ChatMessage.ToolResult("a", "tool", new string('x', 16_000), true),
            ChatMessage.ToolResult(secondResultId, "tool", new string('x', 16_000), true),
            ChatMessage.User("recent"), ChatMessage.User("live"));
        var projection = ContextToolResultFolding.Project(transcript);
        Assert.Empty(projection.AppliedFolds);
        Assert.Same(transcript[2].Message, projection.Messages[2]);
    }

    [Fact]
    public void Fold_ReplaysTheSamePlaceholderAfterImageProjectionChanges()
    {
        var image = new ChatImageAttachment("img", "a.png", "image/png", "aaaa", 3);
        var original = ChatMessage.ToolResult("a", "read", "", true, images: [image]);
        var transcript = Entries(ChatMessage.User("old"), Caller("a", "read", "{}"), original,
            ChatMessage.User("recent"), ChatMessage.User("live"));
        var first = ContextToolResultFolding.Project(transcript);
        transcript[2] = transcript[2] with
        {
            Message = ChatMessage.ToolResult("a", "read", "", true),
            Original = original,
        };
        var replay = ContextToolResultFolding.Project(transcript, first.AppliedFolds, newSavingsTarget: 0);
        Assert.Single(replay.AppliedFolds);
        Assert.Equal(first.Messages[2].Text, replay.Messages[2].Text);
        Assert.Contains("1 images (3 bytes)", replay.Messages[2].Text);
    }

    [Fact]
    public void SummaryBatch_LeavesAnOversizedRoundIntactAndStopsAtItsBoundary()
    {
        var request = Request([]) with
        {
            Model = new ModelConfig { Id = "summary", ContextWindow = 1_000, MaxOutput = 100 },
            MaxTokens = 100,
            System = "Summarize only the supplied transcript.",
        };
        var transcript = new[]
        {
            ChatMessage.User("Old question"), Caller("big", "read_file", "{}"),
            ChatMessage.ToolResult("big", "read_file", "Headline " + new string('界', 50_000) + " Tail", true),
            ChatMessage.User("Protected question"),
        };
        var result = Agent.BuildHardBudgetedSummaryBatch(request, transcript, 0, 3, null, ChatMessage.User("Summarize."));
        Assert.Equal(0, result.End);
        Assert.Empty(result.Input);
        var prefixed = new[] { ChatMessage.User("Complete earlier round"), ChatMessage.Assistant("Reply") }
            .Concat(transcript).ToArray();
        var beforeOversized = Agent.BuildHardBudgetedSummaryBatch(request, prefixed, 0, 5, null, ChatMessage.User("Summarize."));
        Assert.Equal(2, beforeOversized.End);
        Assert.Equal("Complete earlier round", beforeOversized.Input[0].Text);
        Assert.DoesNotContain(beforeOversized.Input, message => message.Text.Contains("Headline"));
        Assert.Equal(0, Agent.BuildHardBudgetedSummaryBatch(request with { System = new string('x', 10_000) },
            transcript, 0, 3, null, ChatMessage.User("Summarize.")).End);
    }

    [Fact]
    public async Task Preparation_AutomaticReachesTargetUsingCheckpoint_AndKeepsOriginalTranscript()
    {
        await WithCompactionRuntime(async (runtime, workspace, client, provider, model, session) =>
        {
            for (var index = 0; index < 4; index++)
            {
                runtime.Sessions.Append(session, ChatMessage.User($"Old question {index}"));
                runtime.Sessions.Append(session, ChatMessage.Assistant(new string('x', index < 2 ? 5_600 : 6_100)));
            }
            runtime.Sessions.Append(session, ChatMessage.User("Recent"));
            runtime.Sessions.Append(session, ChatMessage.Assistant(new string('r', 4_000)));
            var live = new ContextCompactionTurn(session.Messages.Count);
            runtime.Sessions.Append(session, ChatMessage.User("Live"));
            runtime.Sessions.Append(session, Caller("live", "read_file", "{}"));
            runtime.Sessions.Append(session, ChatMessage.ToolResult("live", "read_file", new string('x', 6_000), true));
            runtime.Sessions.Append(session, ChatMessage.User("Live steering"));
            var before = session.Messages.ToArray();
            var source = Agent.BuildContextCompactionSource(session, false, turn: live);
            var request = Request(source.Messages) with { Provider = provider, Model = model, MaxTokens = 500 };
            var budget = ContextRequestBudget.Estimate(request);
            request = request with { MaxTokens = (int)(model.ContextWindow - budget.SafetyMargin
                - budget.EstimatedInputTokens) };
            budget = ContextRequestBudget.Estimate(request);
            Assert.Equal(budget.TriggerLine, budget.EstimatedInputTokens);

            var prepared = await runtime.Agent.PrepareContextRequestAsync(request, session, workspace, live,
                ContextCompactionTrigger.Automatic, source.TranscriptIndices, CancellationToken.None);

            Assert.True(prepared.CanSend);
            Assert.True(prepared.CheckpointSaved);
            Assert.True(prepared.Estimate.EstimatedInputTokens <= prepared.Estimate.TargetLine);
            var summarized = Assert.Single(client.Requests);
            Assert.Equal("compaction", summarized.Purpose);
            Assert.False(ContextRequestBudget.Estimate(summarized).ExceedsSafeBudget);
            Assert.Equal(before, session.Messages);
            Assert.Equal(before.Skip(8), prepared.Request.Messages.TakeLast(6));
            Assert.StartsWith(">>> [Context compaction]", prepared.Request.Messages[0].Text);
        });
    }

    [Fact]
    public async Task Preparation_ProtectedHistoryNearTriggerSkipsSummary_AndOverflowRequiresGain()
    {
        await WithCompactionRuntime(async (runtime, workspace, client, provider, model, session) =>
        {
            runtime.Sessions.Append(session, ChatMessage.User("Recent"));
            runtime.Sessions.Append(session, ChatMessage.Assistant(new string('r', 18_000)));
            var live = new ContextCompactionTurn(session.Messages.Count);
            runtime.Sessions.Append(session, ChatMessage.User("Live"));
            runtime.Sessions.Append(session, Caller("live", "read_file", "{}"));
            runtime.Sessions.Append(session, ChatMessage.ToolResult("live", "read_file", new string('x', 17_000), true));
            var source = Agent.BuildContextCompactionSource(session, false, turn: live);
            var request = Request(source.Messages) with { Provider = provider, Model = model, MaxTokens = 500 };
            var estimate = ContextRequestBudget.Estimate(request);
            request = request with { MaxTokens = (int)(model.ContextWindow - estimate.SafetyMargin
                - estimate.EstimatedInputTokens) };
            Assert.True(ContextRequestBudget.Estimate(request).ShouldAutoCompact);
            var automatic = await runtime.Agent.PrepareContextRequestAsync(request, session, workspace, live,
                ContextCompactionTrigger.Automatic, source.TranscriptIndices, CancellationToken.None);
            Assert.True(automatic.CanSend);
            Assert.False(automatic.CheckpointSaved);
            Assert.NotNull(automatic.Detail);
            var overflow = await runtime.Agent.PrepareContextRequestAsync(request, session, workspace, live,
                ContextCompactionTrigger.Overflow, source.TranscriptIndices, CancellationToken.None);
            Assert.False(overflow.CanSend);
            Assert.Empty(client.Requests);
        });
    }

    [Fact]
    public async Task Preparation_ManualAndOverflowCanFoldWithAutomaticCompactionDisabled()
    {
        await WithCompactionRuntime(async (runtime, workspace, client, provider, model, session) =>
        {
            runtime.ConfigStore.Config.Agent.EnableContextCompaction = false;
            runtime.Sessions.Append(session, ChatMessage.User(""));
            runtime.Sessions.Append(session, Caller("old", "read_file", "{}"));
            var old = ChatMessage.ToolResult("old", "read_file", new string('x', 36_000), true);
            runtime.Sessions.Append(session, old);
            runtime.Sessions.Append(session, ChatMessage.Assistant(""));
            runtime.Sessions.Append(session, ChatMessage.User("Recent question"));
            runtime.Sessions.Append(session, ChatMessage.Assistant(new string('r', 11_000)));
            runtime.Sessions.Append(session, ChatMessage.User("Latest question"));
            runtime.Sessions.Append(session, ChatMessage.Assistant(new string('r', 11_000)));
            var source = Agent.BuildContextCompactionSource(session, false);
            var request = Request(source.Messages) with { Provider = provider, Model = model, MaxTokens = 500 };
            var baseline = ContextRequestBudget.Estimate(request);
            request = request with { MaxTokens = (int)(model.ContextWindow - baseline.SafetyMargin
                - baseline.EstimatedInputTokens) };
            Assert.True(ContextRequestBudget.Estimate(request).ShouldAutoCompact);
            var automatic = await runtime.Agent.PrepareContextRequestAsync(request, session, workspace, new(),
                ContextCompactionTrigger.Automatic, source.TranscriptIndices, CancellationToken.None);
            Assert.Empty(automatic.NewFolds);

            foreach (var trigger in new[] { ContextCompactionTrigger.Manual, ContextCompactionTrigger.Overflow })
            {
                var prepared = await runtime.Agent.PrepareContextRequestAsync(request, session, workspace, new(),
                    trigger, source.TranscriptIndices, CancellationToken.None);
                Assert.True(prepared.CanSend);
                Assert.True(prepared.Estimate.EstimatedInputTokens < baseline.EstimatedInputTokens);
                Assert.True(prepared.Estimate.EstimatedInputTokens <= prepared.Estimate.SafeInputBudget);
                Assert.False(prepared.CheckpointSaved);
                Assert.Single(prepared.NewFolds);
                Assert.Equal("old", prepared.Request.Messages[2].ToolCallId);
                Assert.Same(old, session.Messages[2]);
            }
            Assert.Empty(client.Requests);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Preparation_FoldingRetainsRealRecentRoundAcrossSteeringAndDirectives(bool manual)
    {
        await WithCompactionRuntime(async (runtime, workspace, client, provider, model, session) =>
        {
            var old = ChatMessage.ToolResult("old", "read", new string('o', 36_000), true);
            var recent = ChatMessage.ToolResult("recent", "read", new string('r', 12_000), true);
            ChatMessage[] transcript =
            [
                ChatMessage.User("Old round"), Caller("old", "read", "{}"), old, ChatMessage.Assistant("Old result"),
                ChatMessage.User("Real recent round"), Caller("recent", "read", "{}"), recent,
                ChatMessage.User("Add this constraint as steering"),
                ChatMessage.User(">>> [output truncated] [System Directive: continue]"),
                ChatMessage.User("The automatic verification step reported errors:\nAssess the failure before attempting repairs:"),
                new ChatMessage { Role = ChatRole.Assistant, Text = "Still working", FinishReason = "stop" },
                ChatMessage.User("Untagged steering after a normal reply"), ChatMessage.Assistant("Recent result"),
                ChatMessage.User("Real latest round"), ChatMessage.User(">>> [System Directive: Continue with recovery]"),
            ];
            foreach (var message in transcript) runtime.Sessions.Append(session, message);
            var turn = manual ? new ContextCompactionTurn() : new ContextCompactionTurn(LiveStartIndex: 13);
            var source = Agent.BuildContextCompactionSource(session, false, turn: turn);
            var request = Request(source.Messages) with { Provider = provider, Model = model, MaxTokens = 500 };
            var prepared = await runtime.Agent.PrepareContextRequestAsync(request, session, workspace, turn,
                manual ? ContextCompactionTrigger.Manual : ContextCompactionTrigger.Automatic,
                source.TranscriptIndices, CancellationToken.None);

            Assert.Single(prepared.NewFolds);
            var foldedProjection = manual ? Assert.Single(client.Requests).Messages : prepared.Request.Messages;
            Assert.True(ContextToolResultFolding.IsFoldedPlaceholder(
                Assert.Single(foldedProjection, message => message.ToolCallId == "old")));
            Assert.Equal(manual, prepared.CheckpointSaved);
            Assert.Equal(transcript.Skip(4), prepared.Request.Messages.Skip(manual ? 1 : 4));
            Assert.Same(recent, Assert.Single(prepared.Request.Messages, message => message.ToolCallId == "recent"));
            Assert.Same(old, session.Messages[2]);
            if (!manual) Assert.Empty(client.Requests);
        });
    }

    [Fact]
    public async Task Preparation_SkipsSummaryWhenOldPrefixHasOnlyMessageOverhead()
    {
        await WithCompactionRuntime(async (runtime, workspace, client, provider, model, session) =>
        {
            for (var index = 0; index < 24; index++)
            {
                runtime.Sessions.Append(session, ChatMessage.User(""));
                runtime.Sessions.Append(session, ChatMessage.Assistant(""));
            }
            runtime.Sessions.Append(session, ChatMessage.User("Recent"));
            runtime.Sessions.Append(session, ChatMessage.Assistant(new string('r', 18_000)));
            var turn = new ContextCompactionTurn(LiveStartIndex: session.Messages.Count);
            runtime.Sessions.Append(session, ChatMessage.User("Current"));
            runtime.Sessions.Append(session, ChatMessage.Assistant(new string('r', 15_000)));
            var source = Agent.BuildContextCompactionSource(session, false, turn: turn);
            var request = Request(source.Messages) with { Provider = provider, Model = model, MaxTokens = 500 };
            var estimate = ContextRequestBudget.Estimate(request);
            request = request with { MaxTokens = (int)(model.ContextWindow - estimate.SafetyMargin
                - estimate.EstimatedInputTokens) };
            Assert.True(ContextRequestBudget.Estimate(request).ShouldAutoCompact);
            var result = await runtime.Agent.PrepareContextRequestAsync(request, session, workspace, turn,
                ContextCompactionTrigger.Automatic, source.TranscriptIndices, CancellationToken.None);
            Assert.True(result.CanSend);
            Assert.False(result.CheckpointSaved);
            Assert.Empty(client.Requests);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Preparation_DoesNotRepeatSamePrefixAfterLowGainOrProviderSummaryOverflow(bool providerOverflow)
    {
        await WithCompactionRuntime(async (runtime, workspace, client, provider, model, session) =>
        {
            runtime.Sessions.Append(session, ChatMessage.User("Original question"));
            runtime.Sessions.Append(session, ChatMessage.Assistant(new string('o', 1_500)));
            runtime.Sessions.Append(session, ChatMessage.User("Recent"));
            runtime.Sessions.Append(session, ChatMessage.Assistant(new string('r', 18_000)));
            var turn = new ContextCompactionTurn(LiveStartIndex: session.Messages.Count);
            runtime.Sessions.Append(session, ChatMessage.User("Current"));
            runtime.Sessions.Append(session, ChatMessage.Assistant(new string('r', 15_000)));
            client.Respond = _ => providerOverflow
                ? throw new LlmException("Provider input rejected", 400, retryable: false) { ErrorCode = "context_length_exceeded" }
                : new LlmCompletion { Text = new string('s', 1_440) };

            async Task<ContextRequestPreparation> Prepare(ContextCompactionTrigger trigger)
            {
                var source = Agent.BuildContextCompactionSource(session, false, turn: turn);
                var request = Request(source.Messages) with { Provider = provider, Model = model, MaxTokens = 500 };
                var estimate = ContextRequestBudget.Estimate(request);
                request = request with { MaxTokens = (int)(model.ContextWindow - estimate.SafetyMargin
                    - estimate.EstimatedInputTokens) };
                Assert.True(ContextRequestBudget.Estimate(request).ShouldAutoCompact);
                return await runtime.Agent.PrepareContextRequestAsync(request, session, workspace, turn,
                    trigger, source.TranscriptIndices, CancellationToken.None);
            }

            var first = await Prepare(ContextCompactionTrigger.Automatic);
            Assert.True(first.CanSend);
            Assert.False(first.CheckpointSaved);
            Assert.False(ContextRequestBudget.Estimate(Assert.Single(client.Requests)).ExceedsSafeBudget);
            runtime.Sessions.Append(session, ChatMessage.User("More steering in this same turn"));
            Assert.True((await Prepare(ContextCompactionTrigger.Automatic)).CanSend);
            Assert.False((await Prepare(ContextCompactionTrigger.Overflow)).CanSend);
            Assert.Single(client.Requests);
            Assert.Null(session.ContextCheckpoint);
        });
    }

    [Fact]
    public void SummaryBatch_RepairsIncompleteToolExchangesWithoutLeakingOrphanResults()
    {
        var assistant = Caller("present", "read", "{}");
        assistant.ToolCalls = [assistant.ToolCalls![0], new ToolCallRequest("missing", "read", "{}")];
        var source = new[]
        {
            ChatMessage.User("Old"), assistant, ChatMessage.ToolResult("present", "read", "result", true),
            ChatMessage.ToolResult("orphan", "read", "orphan", false), ChatMessage.User("Done"),
        };
        var batch = Agent.BuildHardBudgetedSummaryBatch(Request([]), source, 0, source.Length, null, ChatMessage.User("Summarize."));
        var returned = batch.Input.Skip(2).Take(2).ToArray();
        Assert.Equal(new[] { "present", "missing" }, returned.Select(x => x.ToolCallId));
        Assert.False(returned[1].ToolSuccess);
        Assert.DoesNotContain(batch.Input, message => message.ToolCallId == "orphan");
    }

    [Fact]
    public void SummaryBatch_FlattensUnrepairableDuplicateCallIds()
    {
        var assistant = Caller("duplicate", "read", "{}");
        assistant.ToolCalls = [assistant.ToolCalls![0], assistant.ToolCalls[0]];
        var source = new[]
        {
            ChatMessage.User("Old request"), assistant, ChatMessage.ToolResult("duplicate", "read", "result", true),
        };
        var request = Request([]);
        var batch = Agent.BuildHardBudgetedSummaryBatch(request, source, 0, source.Length, null, ChatMessage.User("Summarize."));
        Assert.Equal(source.Length, batch.End);
        Assert.Contains("result", batch.Input[0].Text);
        Assert.DoesNotContain(batch.Input, message => message.ToolCallId is not null || message.ToolCalls is { Count: > 0 });
        Assert.False(ContextRequestBudget.Estimate(request with { Messages = batch.Input }).ExceedsSafeBudget);
    }

    [Fact]
    public void Source_RepairsLegacyGroupsAndKeepsOriginalIndicesIncludingReorderedResults()
    {
        var legal = Caller("b", "read", "{}");
        legal.ToolCalls = [legal.ToolCalls![0], new ToolCallRequest("a", "read", "{}")];
        var malformed = Caller("c", "read", "{}");
        malformed.ToolCalls = [malformed.ToolCalls![0], new ToolCallRequest("c", "duplicate", "{}"),
            new ToolCallRequest("", "invalid", "{}"), new ToolCallRequest("missing", "read", "{}")];
        ChatMessage[] transcript =
        [
            ChatMessage.ToolResult("orphan-first", "read", "orphan", true),
            ChatMessage.User("Start"), legal, ChatMessage.ToolResult("a", "read", "a", true),
            ChatMessage.ToolResult("b", "read", "b", true), ChatMessage.User("Continue"), malformed,
            ChatMessage.ToolResult("c", "read", "first c", true), ChatMessage.ToolResult("c", "read", "extra c", true),
            ChatMessage.ToolResult("orphan-last", "read", "orphan", true),
        ];
        var session = new AgentSession { Header = new SessionHeader(), FilePath = ":memory:" };
        session.Messages.AddRange(transcript);
        var source = Agent.BuildContextCompactionSource(session, true);
        Assert.Equal(new int?[] { 1, 2, 4, 3, 5, 6, 7, null }, source.TranscriptIndices);
        Assert.Same(legal, source.Messages[1]);
        Assert.Equal(new[] { "b", "a", "c", "missing" }, source.Messages.Where(x => x.Role == ChatRole.Tool).Select(x => x.ToolCallId));
        Assert.Equal(new[] { "c", "missing" }, source.Messages[5].ToolCalls!.Select(x => x.Id));
        Assert.Equal("first c", source.Messages[6].Text);
        Assert.False(source.Messages[^1].ToolSuccess);
        Assert.Equal(transcript, session.Messages);
        Assert.Equal(4, malformed.ToolCalls!.Count);
    }

    [Fact]
    public async Task RunTurn_RepairsLegacyHistoryBeforeSendAndReplaysIdenticalToolPairingAfterOverflow()
    {
        await WithCompactionRuntime(async (runtime, workspace, client, _, model, session) =>
        {
            model.ContextWindow = 64_000;
            runtime.ConfigStore.Config.Agent.EnableContextCompaction = false;
            runtime.Sessions.Append(session, ChatMessage.User("Old round"));
            runtime.Sessions.Append(session, Caller("old", "read", "{}"));
            var large = ChatMessage.ToolResult("old", "read", new string('o', 48_000), true);
            runtime.Sessions.Append(session, large);
            runtime.Sessions.Append(session, ChatMessage.Assistant("Old complete"));
            runtime.Sessions.Append(session, ChatMessage.User("Recent round"));
            var incomplete = Caller("present", "read", "{}");
            incomplete.ToolCalls = [incomplete.ToolCalls![0], new ToolCallRequest("missing", "read", "{}")];
            runtime.Sessions.Append(session, incomplete);
            runtime.Sessions.Append(session, ChatMessage.ToolResult("present", "read", "original result", true));
            runtime.Sessions.Append(session, ChatMessage.ToolResult("orphan", "read", "orphan", true));
            runtime.Sessions.Append(session, ChatMessage.Assistant("Recent complete"));
            var before = session.Messages.ToArray();
            client.Respond = _ => client.Requests.Count == 1
                ? throw new LlmException("Provider input rejected", 400, retryable: false) { ErrorCode = "context_length_exceeded" }
                : new LlmCompletion { Text = "Complete.", FinishReason = "stop" };

            var result = await runtime.Agent.RunTurnAsync(session, workspace, "Current request", CancellationToken.None,
                captureCrossSessionMemory: false);

            Assert.Null(result.Error);
            Assert.Equal(2, client.Requests.Count);
            var first = client.Requests[0].Messages;
            var replay = client.Requests[1].Messages;
            Assert.NotEqual(first.Single(x => x.ToolCallId == "old").Text, replay.Single(x => x.ToolCallId == "old").Text);
            foreach (var messages in new[] { first, replay })
            {
                var index = messages.ToList().FindIndex(x => x.ToolCalls?.Any(call => call.Id == "present") == true);
                Assert.True(index >= 0);
                Assert.Equal(messages[index].ToolCalls!.Select(call => call.Id), messages.Skip(index + 1).Take(2).Select(x => x.ToolCallId));
                Assert.DoesNotContain(messages, x => x.ToolCallId == "orphan");
            }
            Assert.Equal(first.Where(x => x.ToolCallId is "present" or "missing").Select(x => (x.ToolCallId, x.Text, x.ToolSuccess)),
                replay.Where(x => x.ToolCallId is "present" or "missing").Select(x => (x.ToolCallId, x.Text, x.ToolSuccess)));
            Assert.Equal(before.Select(TranscriptContent), session.Messages.Take(before.Length).Select(TranscriptContent));

            static (ChatRole Role, string Text, string? ToolCallId, string Calls) TranscriptContent(ChatMessage message) =>
                (message.Role, message.Text, message.ToolCallId, string.Join(",", message.ToolCalls?.Select(call => call.Id) ?? []));
        });
    }

    [Fact]
    public async Task TurnStartMarkers_SurviveSqliteReloadAndForkAndProtectRecentRoundAcrossRepeatedSteering()
    {
        await WithCompactionRuntime(async (runtime, workspace, client, provider, model, session) =>
        {
            model.ContextWindow = 64_000;
            runtime.ConfigStore.Config.Agent.EnableContextCompaction = false;
            runtime.Sessions.Append(session, ChatMessage.User("Legacy round"));
            runtime.Sessions.Append(session, Caller("old", "read", "{}"));
            runtime.Sessions.Append(session, ChatMessage.ToolResult("old", "read", new string('o', 48_000), true));
            runtime.Sessions.Append(session, new ChatMessage
            {
                Role = ChatRole.Assistant, Text = "Legacy reply", StartsTurn = true,
            });
            var recentStart = session.Messages.Count;
            var steering = new AgentSteeringQueue();
            var reply = 0;
            client.Respond = _ =>
            {
                if (reply < 3) Assert.True(steering.TryEnqueue(ChatMessage.User($"Steering {reply + 1}")));
                return new LlmCompletion { Text = reply++ == 0 ? new string('r', 26_000) : "Ready.", FinishReason = "stop" };
            };
            var image = new ChatImageAttachment("diagram", "a.png", "image/png", "AAAA", 3);
            var recent = await runtime.Agent.RunTurnAsync(session, workspace, "Real recent turn", CancellationToken.None,
                images: [image], steering: steering, captureCrossSessionMemory: false);
            Assert.Null(recent.Error);
            Assert.Equal(4, reply);
            Assert.Equal(new[] { "Steering 1", "Steering 2", "Steering 3" }, session.Messages
                .Where(message => message.Text.StartsWith("Steering ", StringComparison.Ordinal)).Select(message => message.Text));

            client.Respond = _ => new LlmCompletion { Text = "Latest reply", FinishReason = "stop" };
            var latest = await runtime.Agent.RunTurnAsync(session, workspace, "Real latest turn", CancellationToken.None,
                captureCrossSessionMemory: false);
            Assert.Null(latest.Error);

            var reloaded = Assert.IsType<AgentSession>(runtime.Sessions.Load(workspace, session.Header.Id));
            var fork = runtime.Sessions.Fork(workspace, reloaded.Header.Id, keepMessageCount: reloaded.Messages.Count);
            var reloadedFork = Assert.IsType<AgentSession>(runtime.Sessions.Load(workspace, fork.Header.Id));
            var requestsBeforeCompaction = client.Requests.Count;
            foreach (var loaded in new[] { reloaded, reloadedFork })
            {
                Assert.Equal(new[] { "Real recent turn", "Real latest turn" }, loaded.Messages
                    .Where(message => message.StartsTurn).Select(message => message.Text));
                Assert.False(loaded.Messages[3].StartsTurn);
                var source = Agent.BuildContextCompactionSource(loaded, includeImages: false);
                Assert.True(source.Messages[recentStart].StartsTurn);
                Assert.Null(source.Messages[recentStart].Images);
                var request = Request(source.Messages) with
                {
                    Provider = provider,
                    Model = new ModelConfig { Id = model.Id, ContextWindow = 10_000, MaxOutput = 500 },
                    MaxTokens = 500,
                };
                var prepared = await runtime.Agent.PrepareContextRequestAsync(request, loaded, workspace, new(),
                    ContextCompactionTrigger.Manual, source.TranscriptIndices, CancellationToken.None);

                Assert.True(prepared.CanSend);
                Assert.Single(prepared.NewFolds);
                Assert.True(prepared.Estimate.EstimatedInputTokens > prepared.Estimate.TargetLine);
                Assert.True(prepared.CheckpointSaved);
                Assert.Equal(recentStart, loaded.ContextCheckpoint?.CoveredMessageCount);
                Assert.Equal(loaded.Messages.Skip(recentStart).Select(message => message.Text),
                    prepared.Request.Messages.Skip(1).Select(message => message.Text));
            }
            Assert.Equal(2, client.Requests.Count - requestsBeforeCompaction);
            Assert.All(client.Requests.Skip(requestsBeforeCompaction), request =>
                Assert.DoesNotContain(request.Messages, message => message.Text.StartsWith("Real ", StringComparison.Ordinal)));
        });
    }

    [Fact]
    public void TurnStartMarkers_IgnoreNonUserMarkersAndFallBackForEarlierUnmarkedTurns()
    {
        var session = new AgentSession { Header = new SessionHeader(), FilePath = ":memory:" };
        var legacyStart = ChatMessage.User("Legacy recent turn");
        session.Messages.AddRange([
            ChatMessage.User("Legacy older turn"), ChatMessage.Assistant("Older reply"),
            legacyStart, ChatMessage.Assistant("Legacy recent reply"),
            ChatMessage.User("Real latest turn", images: null, startsTurn: true),
            new ChatMessage { Role = ChatRole.Assistant, StartsTurn = true, Text = "Stray non-user marker" },
            ChatMessage.User("Steering"), ChatMessage.Assistant("Last reply"),
        ]);
        session.ContextCheckpoint = new SessionContextCheckpoint(3, "Previous summary");
        var source = Agent.BuildContextCompactionSource(session, includeImages: false);
        Assert.Same(legacyStart, source.Messages[1]);
        Assert.Equal(2, source.TranscriptIndices[1]);
    }

    private static async Task WithCompactionRuntime(
        Func<SeekClawRuntime, WorkspaceInfo, SummaryClient, ProviderConfig, ModelConfig, AgentSession, Task> run)
    {
        using var directory = new TempDirectory();
        var workspace = new WorkspaceManager().CreateGlobal(Path.Combine(directory.Path, "global"));
        var store = new ConfigStore(Path.Combine(directory.Path, "config.json"), Path.Combine(directory.Path, "state.json"));
        var model = new ModelConfig { Id = "compaction-test", ContextWindow = 10_000, MaxOutput = 500 };
        var provider = new ProviderConfig { Id = "test", BaseUrl = "https://test.invalid", Models = [model] };
        store.Config.Providers = [provider];
        store.Config.Provider = provider.Id;
        store.Config.Model = model.Id;
        var client = new SummaryClient();
        await using var runtime = SeekClawRuntime.CreateIsolated(workspace, configureServices: services =>
        {
            services.AddSingleton<IConfigStore>(store);
            services.AddSingleton(new SeekClawDatabase(Path.Combine(directory.Path, "seekclaw.db")));
            services.AddSingleton<ILlmClientFactory>(client);
            services.AddSingleton(new CircuitBreaker(store.Config.Routing.Retry));
        });
        await run(runtime, workspace, client, provider, model, runtime.Sessions.Create(workspace));
    }

    private sealed class SummaryClient : ILlmClientFactory, ILlmClient
    {
        public string Kind => "openai";
        public Func<LlmRequest, LlmCompletion>? Respond { get; set; }
        public List<LlmRequest> Requests { get; } = [];
        public ILlmClient GetClient(string providerKind) => this;

        public async IAsyncEnumerable<LlmStreamEvent> StreamAsync(LlmRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            await Task.Yield();
            yield return new LlmCompleted(Respond?.Invoke(request) ?? new LlmCompletion { Text = "Checkpoint." });
        }
    }

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("seekclaw-context-").FullName;
        public void Dispose()
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(Path, recursive: true);
        }
    }

    private static ChatMessage Caller(string id, string name, string arguments) =>
        new() { Role = ChatRole.Assistant, ToolCalls = [new ToolCallRequest(id, name, arguments)] };

    private static ChatImageAttachment Image(string data, string mediaType) =>
        new("image", "image", mediaType, data, data.Length);

    private static ChatImageAttachment Image(byte[] bytes, string mediaType) =>
        Image(Convert.ToBase64String(bytes), mediaType);

    private static byte[] PngHeader(int width, int height)
    {
        var bytes = new byte[24];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(bytes, 0);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8, 4), 13);
        "IHDR"u8.CopyTo(bytes.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(16, 4), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20, 4), (uint)height);
        return bytes;
    }

    private static byte[] GifHeader(int width, int height)
    {
        var bytes = new byte[10];
        "GIF89a"u8.CopyTo(bytes);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(6, 2), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(8, 2), (ushort)height);
        return bytes;
    }

    private static byte[] JpegHeader(int width, int height)
    {
        var bytes = new byte[15];
        bytes[0] = 0xFF;
        bytes[1] = 0xD8;
        bytes[2] = 0xFF;
        bytes[3] = 0xC0;
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(4, 2), 11);
        bytes[6] = 8;
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(7, 2), (ushort)height);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(9, 2), (ushort)width);
        bytes[11] = 3;
        return bytes;
    }

    private static byte[] WebPHeader(int width, int height, string kind)
    {
        if (kind == "VP8X")
        {
            var bytes = new byte[30];
            "RIFF"u8.CopyTo(bytes);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), 22);
            "WEBP"u8.CopyTo(bytes.AsSpan(8));
            "VP8X"u8.CopyTo(bytes.AsSpan(12));
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16, 4), 10);
            WriteUInt24LittleEndian(bytes.AsSpan(24, 3), width - 1);
            WriteUInt24LittleEndian(bytes.AsSpan(27, 3), height - 1);
            return bytes;
        }

        if (kind == "VP8L")
        {
            var bytes = new byte[25];
            "RIFF"u8.CopyTo(bytes);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), 17);
            "WEBP"u8.CopyTo(bytes.AsSpan(8));
            "VP8L"u8.CopyTo(bytes.AsSpan(12));
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16, 4), 5);
            bytes[20] = 0x2F;
            var bits = (uint)(width - 1) | ((uint)(height - 1) << 14);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(21, 4), bits);
            return bytes;
        }

        var vp8 = new byte[30];
        "RIFF"u8.CopyTo(vp8);
        BinaryPrimitives.WriteUInt32LittleEndian(vp8.AsSpan(4, 4), 22);
        "WEBP"u8.CopyTo(vp8.AsSpan(8));
        "VP8 "u8.CopyTo(vp8.AsSpan(12));
        BinaryPrimitives.WriteUInt32LittleEndian(vp8.AsSpan(16, 4), 10);
        vp8[23] = 0x9D;
        vp8[24] = 0x01;
        vp8[25] = 0x2A;
        BinaryPrimitives.WriteUInt16LittleEndian(vp8.AsSpan(26, 2), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(vp8.AsSpan(28, 2), (ushort)height);
        return vp8;
    }

    private static void WriteUInt24LittleEndian(Span<byte> destination, int value)
    {
        destination[0] = (byte)value;
        destination[1] = (byte)(value >> 8);
        destination[2] = (byte)(value >> 16);
    }

    private static ContextTranscriptMessage[] Entries(params ChatMessage[] messages) =>
        messages.Select((message, index) => new ContextTranscriptMessage(index + 1, message)).ToArray();

    private static LlmRequest Request(IReadOnlyList<ChatMessage> messages) => new()
    {
        Provider = new ProviderConfig { Id = "p", BaseUrl = "https://sample.invalid" },
        Model = new ModelConfig { Id = "m", ContextWindow = 128_000, MaxOutput = 8_192 },
        Messages = messages,
        MaxTokens = 2_000,
    };
}
