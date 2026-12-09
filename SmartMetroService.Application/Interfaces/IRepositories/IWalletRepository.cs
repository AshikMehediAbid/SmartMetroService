using SmartMetroService.Domain.Entities;

namespace SmartMetroService.Application.Interfaces.IRepositories;

public interface IWalletRepository : IRepository<UserWallet>
{
    Task<double> GetBalanceByUserIdAsync(Guid userId);
    Task<UserWallet?> GetWalletByUserIdAsync(Guid userId);

    // Debits only if the balance still covers the amount; returns the number of rows changed (0 or 1).
    Task<int> TryDebitAsync(Guid walletId, double amount);
}
