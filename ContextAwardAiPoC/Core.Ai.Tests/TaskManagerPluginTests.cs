using Core.Ai.Contracts;
using Microsoft.SemanticKernel;
using TaskManager.Helper.Plugins;
using Xunit;
using TaskModel = TaskManager.Helper.Models.Task;

namespace Core.Ai.Tests;

public class TaskManagerPluginTests
{
    private sealed class InMemoryVectorStore : IVectorStoreMemory
    {
        private readonly List<object> _items = [];

        public Task<T[]?> AddAsync<T>(params T[] item) where T : class
        {
            _items.AddRange(item);
            return Task.FromResult<T[]?>(item);
        }

        public Task<T> UpdateAsync<T>(T item) where T : class
        {
            return Task.FromResult(item);
        }

        public Task<T> DeleteAsync<T>(T item) where T : class
        {
            _items.Remove(item);
            return Task.FromResult(item);
        }

        public Task<IEnumerable<(T[] entities, float score)>> Search<T>(byte[] embeddingsQuery, int topK) where T : class
        {
            var matches = _items.OfType<T>().Take(topK).ToArray();
            IEnumerable<(T[] entities, float score)> result = matches.Length > 0
                ? [(matches, 1.0f)]
                : [];
            return Task.FromResult(result);
        }

        public Task<IEnumerable<(T[] entities, float score)>> Search<T>(string textQuery, int topK) where T : class
        {
            var matches = _items.OfType<T>()
                .Where(entity => (entity.ToString() ?? string.Empty).Contains(textQuery, StringComparison.OrdinalIgnoreCase)
                    || typeof(T).GetProperties()
                        .Select(p => p.GetValue(entity)?.ToString())
                        .Any(v => v is not null && v.Contains(textQuery, StringComparison.OrdinalIgnoreCase)))
                .Take(topK)
                .ToArray();

            IEnumerable<(T[] entities, float score)> result = matches.Length > 0
                ? [(matches, 0.95f)]
                : [];
            return Task.FromResult(result);
        }
    }

    private sealed class FailingVectorStore : IVectorStoreMemory
    {
        public Task<T[]?> AddAsync<T>(params T[] item) where T : class =>
            throw new InvalidOperationException("Simulated vector store failure.");

        public Task<T> UpdateAsync<T>(T item) where T : class => throw new NotImplementedException();
        public Task<T> DeleteAsync<T>(T item) where T : class => throw new NotImplementedException();
        public Task<IEnumerable<(T[] entities, float score)>> Search<T>(byte[] embeddingsQuery, int topK) where T : class => throw new NotImplementedException();
        public Task<IEnumerable<(T[] entities, float score)>> Search<T>(string textQuery, int topK) where T : class => throw new NotImplementedException();
    }

    [Fact]
    public void TaskManagerPlugin_ExposesAddTaskKernelFunction()
    {
        var plugin = KernelPluginFactory.CreateFromObject(new TaskManagerPlugin(new InMemoryVectorStore()));

        Assert.True(plugin.TryGetFunction("add_task", out var function));
        Assert.NotNull(function);
    }

    [Fact]
    public async Task AddTaskAsync_PersistsTaskToVectorMemory_AndIsSearchable()
    {
        var store = new InMemoryVectorStore();
        var plugin = new TaskManagerPlugin(store);
        var task = new TaskModel
        {
            Id = Guid.NewGuid(),
            Title = "Verify vector memory",
            Description = "Run offline unit tests for Semantic Kernel plugin",
            Status = false
        };

        var added = await plugin.AddTaskAsync(task);
        var searchResults = (await store.Search<TaskModel>("Semantic Kernel", topK: 5)).ToList();

        Assert.NotNull(added);
        Assert.Equal(task.Id, added!.Id);
        Assert.Single(searchResults);
        Assert.Contains(searchResults[0].entities, t => t.Id == task.Id);
    }

    [Fact]
    public async Task AddTaskAsync_ReturnsNull_WhenVectorStoreThrows()
    {
        var plugin = new TaskManagerPlugin(new FailingVectorStore());
        var task = new TaskModel
        {
            Id = Guid.NewGuid(),
            Title = "Failing task",
            Description = "Should return null on store error",
            Status = false
        };

        var result = await plugin.AddTaskAsync(task);

        Assert.Null(result);
    }
}
