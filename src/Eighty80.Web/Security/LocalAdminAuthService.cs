using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Identity;

namespace Eighty80.Web.Security;

public sealed class LocalAdminAuthService
{
    private const string DummyUserKey = "dummy@8080.local";
    private readonly PasswordHasher<string> _hasher = new();
    private readonly string _adminEmail;
    private readonly string? _passwordHash;
    private readonly string _dummyHash;

    public bool HasExplicitEmail { get; }
    public bool IsConfigured => !string.IsNullOrWhiteSpace(_passwordHash);
    public bool IsCloudOpsConfigured => HasExplicitEmail && IsConfigured;
    public bool UsedPlaintextPassword { get; }
    public string AdminEmail => _adminEmail;

    public LocalAdminAuthService(string? adminEmail, string? passwordHash, string? plaintextPassword)
    {
        HasExplicitEmail = !string.IsNullOrWhiteSpace(adminEmail);
        _adminEmail = HasExplicitEmail ? adminEmail!.Trim() : "admin@localhost";
        _dummyHash = _hasher.HashPassword(DummyUserKey, Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)));

        if (!string.IsNullOrWhiteSpace(passwordHash))
        {
            _passwordHash = passwordHash.Trim();
        }
        else if (!string.IsNullOrWhiteSpace(plaintextPassword))
        {
            _passwordHash = _hasher.HashPassword(_adminEmail, plaintextPassword);
            UsedPlaintextPassword = true;
        }
    }

    public bool VerifyCredentials(string? email, string? password)
    {
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrEmpty(password) || !IsConfigured)
        {
            // Run a dummy hash check to avoid fast-fail timing variance
            _hasher.VerifyHashedPassword(DummyUserKey, _dummyHash, password ?? string.Empty);
            return false;
        }

        var emailBytes = Encoding.UTF8.GetBytes(email.Trim().ToLowerInvariant());
        var expectedBytes = Encoding.UTF8.GetBytes(_adminEmail.ToLowerInvariant());
        var emailMatches = emailBytes.Length == expectedBytes.Length &&
                           CryptographicOperations.FixedTimeEquals(emailBytes, expectedBytes);

        var hashToCheck = emailMatches ? _passwordHash! : _dummyHash;
        var userKey = emailMatches ? _adminEmail : DummyUserKey;
        var result = _hasher.VerifyHashedPassword(userKey, hashToCheck, password);

        return emailMatches &&
               (result is PasswordVerificationResult.Success or PasswordVerificationResult.SuccessRehashNeeded);
    }

    public string HashPasswordForEmail(string email, string password) =>
        _hasher.HashPassword(email.Trim(), password);
}
