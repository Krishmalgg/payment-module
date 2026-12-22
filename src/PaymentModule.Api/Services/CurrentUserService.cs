using System.Security.Claims;
using PaymentModule.Application.Common.Interfaces;

namespace PaymentModule.Api.Services;

public class CurrentUserService : ICurrentUserService
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public CurrentUserService(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public string? CustomerRef
    {
        get
        {
            var value = _httpContextAccessor.HttpContext?.User?.FindFirstValue(ClaimTypes.NameIdentifier)?.Trim();
            return string.IsNullOrEmpty(value) ? null : value;
        }
    }
}
