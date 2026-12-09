using Microsoft.EntityFrameworkCore;
using Microsoft.Data.SqlClient;
using SmartMetroService.Application.Exceptions;
using SmartMetroService.Application.Interfaces.IRepositories;
using SmartMetroService.Domain.Entities;
using SmartMetroService.Storage.Sql;

namespace SmartMetroService.Storage.Repositories;

public class UnitOfWork : IUnitOfWork
{
    private readonly MyApplicationDbContext _db;

    public IAccountRepository AccountRepository { get; }
    public IUserOTPRepository UserTokenRepository { get; }
    public IStationRepository StationRepository { get; }
    public IStationDistanceRepository StationDistanceRepository { get; }
    public IUserOTPRepository UserOtpRepository { get; }
    public ITokenRepository TokenRepository { get; }
    public IAdminRepository AdminRepository { get; }
    public IWalletRepository WalletRepository { get; }
    public ITicketRepository TicketRepository { get; }
    public IPaymentRepository PaymentRepository { get; }
    public IRapidPassRepository RapidPassRepository { get; }
    public IJourneyRepository JourneyRepository { get; }

    public UnitOfWork(MyApplicationDbContext db,
        IAccountRepository accountRepo,
        IUserOTPRepository userOtpRepository,
        IStationRepository stationRepository,
        IStationDistanceRepository stationDistanceRepository,
        ITokenRepository tokenRepo,
        IAdminRepository adminRepo,
        IWalletRepository walletRepo,
        ITicketRepository ticketRepo,
        IPaymentRepository paymentRepo,
        IRapidPassRepository rapidPassRepo,
        IJourneyRepository journeyRepo){
        _db = db;

        AccountRepository = accountRepo;
        StationRepository = stationRepository;
        StationDistanceRepository = stationDistanceRepository;
        UserOtpRepository = userOtpRepository;
        TokenRepository = tokenRepo;
        AdminRepository = adminRepo;
        WalletRepository = walletRepo;
        TicketRepository = ticketRepo;
        PaymentRepository = paymentRepo;
        RapidPassRepository = rapidPassRepo;
        JourneyRepository = journeyRepo;

    }

    public async Task<int> CompleteAsync()
    {
        try
        {
            return await _db.SaveChangesAsync();
        }
        catch (DbUpdateException ex) when (IsOpenTripUniqueViolation(ex))
        {
            // The failed insert stays tracked as Added; detach it so a later save in this scope cannot retry it.
            foreach (var entry in _db.ChangeTracker.Entries<Journey>().Where(e => e.State == EntityState.Added).ToList())
                entry.State = EntityState.Detached;

            throw new JourneyConflictException(ex);
        }
    }

    public async Task<IUnitOfWorkTransaction> BeginTransactionAsync()
    {
        var transaction = await _db.Database.BeginTransactionAsync();

        return new UnitOfWorkTransaction(transaction);
    }

    // 2601 and 2627 are SQL Server's unique-index and unique-constraint violations. Only the journey indexes
    // (IX_Journeys_RapidPassId_Open, IX_Journeys_TicketId) are translated; any other violation is left alone.
    // SQL Server quotes the index name in the message, so the quoted name is matched exactly.
    private static bool IsOpenTripUniqueViolation(DbUpdateException ex) =>
        ex.InnerException is SqlException { Number: 2601 or 2627 } sql
        && (sql.Message.Contains($"'{JourneyIndexNames.RapidPassOpen}'", StringComparison.Ordinal)
            || sql.Message.Contains($"'{JourneyIndexNames.TicketId}'", StringComparison.Ordinal));

    public void Dispose()
    {
        _db.Dispose();
    }
}
