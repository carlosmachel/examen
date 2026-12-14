using Examen.Core.Domain;

namespace Examen.Core.Ports;

public interface IWorkItemStore
{
    Task SaveAsync(WorkItemContext context, CancellationToken cancellationToken = default);
    Task<WorkItemContext?> LoadAsync(string workItemId, CancellationToken cancellationToken = default);
    Task<bool> ExistsAsync(string workItemId, CancellationToken cancellationToken = default);
}
