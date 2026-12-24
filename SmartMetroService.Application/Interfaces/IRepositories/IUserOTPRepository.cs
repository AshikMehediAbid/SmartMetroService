using SmartMetroService.Application.Models;
using SmartMetroService.Domain.Entities;

namespace SmartMetroService.Application.Interfaces.IRepositories;

public interface IUserOTPRepository : IRepository<UserOTP>
{
    Task<UserOTP?> GetOtpDataAsync(OtpVerificationDto otpVerificationDto);
}
