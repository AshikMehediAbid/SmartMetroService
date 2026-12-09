using Microsoft.EntityFrameworkCore.Storage;
using SmartMetroService.Application.Interfaces.IRepositories;

namespace SmartMetroService.Storage.Repositories;

internal sealed class UnitOfWorkTransaction : IUnitOfWorkTransaction
{
    private readonly IDbContextTransaction _transaction;

    public UnitOfWorkTransaction(IDbContextTransaction transaction)
    {
        _transaction = transaction;
    }

    public Task CommitAsync() => _transaction.CommitAsync();

    public Task RollbackAsync() => _transaction.RollbackAsync();

    public ValueTask DisposeAsync() => _transaction.DisposeAsync();
}
