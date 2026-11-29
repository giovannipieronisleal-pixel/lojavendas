using lojavendas.Models;

namespace lojavendas.Services;

public interface ILocalAuthenticationService
{
    EmployeeRecord? CurrentEmployee { get; }
    bool KeepSignedIn { get; }
    int DataVersion { get; }
    Task<bool> AuthenticateAsync(string username, string password, bool keepSignedIn = false);
    Task<bool> TryRestoreSessionAsync();
    void SignOut();
    Task<IReadOnlyList<EmployeeRecord>> GetEmployeesAsync();
    Task CreateEmployeeAsync(EmployeeInput employee);
    Task UpdateEmployeeAsync(EmployeeInput employee);
}
