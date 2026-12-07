namespace SmartMetroService.Application.Interfaces.IRepositories;

// One database transaction across several repository calls. Anything not committed is rolled back on dispose.
public interface IUnitOfWorkTransaction : IAsyncDisposable
{
    Task CommitAsync();
    Task RollbackAsync();
}
