// Copyright 2026 SharpHarness
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Immutable;
using SharpHarness.Abstractions;

namespace SharpHarness.Core;

internal static class HistoryAssembly
{
    internal static ImmutableArray<ToolResult> NormalizeResults(IEnumerable<ToolResult> source)
    {
        var results = source.OrderBy(r => r.CallIndex).ToImmutableArray();
        if (results.Select(r => r.CallIndex).Distinct().Count() != results.Length ||
            results.Select(r => r.InvocationId).Distinct().Count() != results.Length)
            throw AgentRuntime.Failure(ErrorCode.IncompatibleSchema);
        return results;
    }

    internal static ImmutableArray<Message> Build(ImmutableArray<AgentEventEnvelope> journal)
    {
        var messages = ImmutableArray.CreateBuilder<Message>();
        var results = new List<ToolResult>();
        var steers = new List<Message>();
        Guid? resultRequest = null;

        void FlushResults()
        {
            foreach (var result in NormalizeResults(results))
                messages.Add(new(MessageRole.Tool, [new ToolResultPart(result)]));
            results.Clear();
            resultRequest = null;
        }

        void FlushSteers()
        {
            messages.AddRange(steers);
            steers.Clear();
        }

        foreach (var fact in journal)
        {
            switch (fact.Payload)
            {
                case TurnStarted start:
                    FlushResults();
                    FlushSteers();
                    messages.Add(new(MessageRole.User, start.Input.Content));
                    break;
                case TurnSteered steer:
                    // Constraints committed during an in-flight request belong to
                    // later checkpoints, never to that immutable request snapshot.
                    steers.Add(new(MessageRole.User, steer.Content));
                    break;
                case ModelResponseRecorded model:
                    FlushResults();
                    messages.Add(model.Response.Message);
                    break;
                case ToolCompleted tool:
                    if (resultRequest is not null && resultRequest != tool.RequestId)
                        FlushResults();
                    resultRequest = tool.RequestId;
                    results.Add(tool.Result);
                    break;
                case TurnCompleted:
                    FlushResults();
                    FlushSteers();
                    break;
            }
        }

        FlushResults();
        FlushSteers();
        return messages.ToImmutable();
    }
}
