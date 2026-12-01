using Enver.API.Http;

namespace Enver.API.Features.Authentication.Application.Ports;

public interface IRegistrationPhoneStore
{
    // Confirm the requested phone without overwriting a profile that already exists.
    Task<bool> InitializePhoneAsync(Guid accountId, string phone, RequestBudget budget);
}
