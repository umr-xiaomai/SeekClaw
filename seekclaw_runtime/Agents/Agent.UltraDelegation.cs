using SeekClaw.Runtime.Providers;
using SeekClaw.Runtime.SubAgents;

namespace SeekClaw.Runtime.Agents;

public sealed partial class Agent
{
    private static IEnumerable<IReadOnlyList<ToolCallRequest>> SplitUltraToolBatch(IReadOnlyList<ToolCallRequest> batch)
    {
        var limit = Math.Min(SubAgentTaskManager.MaxUltraConcurrentRunsPerParent, SubAgentTaskManager.MaxUltraConcurrentRunsPerProvider);
        var start = 0;
        var count = 0;
        for (var index = 0; index < batch.Count; index++)
        {
            if (!batch[index].Name.Equals(InvokeSubAgentTool.ToolName, StringComparison.OrdinalIgnoreCase) || ++count <= limit)
                continue;
            yield return batch.Skip(start).Take(index - start).ToArray();
            start = index;
            count = 1;
        }
        yield return start == 0 ? batch : batch.Skip(start).ToArray();
    }
}
