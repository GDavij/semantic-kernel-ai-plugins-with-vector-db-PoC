using System.ComponentModel;
using Core.Ai.Contracts;
using Microsoft.Extensions.AI;

namespace TaskManager.Helper.Plugins;

public sealed class TaskManagerPlugin
{
    private readonly IVectorStoreMemory _vectorStore;

    public TaskManagerPlugin(IVectorStoreMemory vectorStore)
    {
        _vectorStore = vectorStore;
    }

    [Description("This function adds a new task to the memory.")]
    public async Task<Models.Task?> AddTaskAsync(
        [Description("This is a task with an Id, Name, Description and Done Properties")] Models.Task task)
    {
        try
        {
            await _vectorStore.AddAsync(task);
            return task;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public AITool AsAITool() =>
        AIFunctionFactory.Create(
            AddTaskAsync,
            name: "add_task",
            description: "Adds a new task to vector memory.");
}
