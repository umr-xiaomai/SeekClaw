using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.SubAgents;

namespace SeekClaw.Runtime.Agents;

public sealed partial class Agent
{
    private int SubAgentConcurrencyLimit(string parent) =>
        (toolRegistry.Resolve(InvokeSubAgentTool.ToolName) as InvokeSubAgentTool)?.ConcurrencyLimit(parent)
            ?? SubAgentTaskManager.DefaultConcurrentRunsPerParent;

    internal static IEnumerable<IReadOnlyList<ToolCallRequest>> SplitSubAgentToolBatch(IReadOnlyList<ToolCallRequest> batch, Func<int> getLimit)
    {
        var limit = getLimit();
        var start = 0;
        var count = 0;
        for (var index = 0; index < batch.Count; index++)
        {
            if (!batch[index].Name.Equals(InvokeSubAgentTool.ToolName, StringComparison.OrdinalIgnoreCase) || ++count <= limit)
                continue;
            yield return batch.Skip(start).Take(index - start).ToArray();
            limit = getLimit();
            start = index;
            count = 1;
        }
        yield return start == 0 ? batch : batch.Skip(start).ToArray();
    }
}
