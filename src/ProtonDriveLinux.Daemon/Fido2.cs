using Proton.Drive.Shared.Authentication;
using Proton.Drive.Sdk.Sync.Shared.Authentication;

namespace ProtonDriveLinux.Daemon;

/// <summary>Security keys are handled by the browser during web sign-in.</summary>
internal sealed class NoFido2 : IFido2Authenticator
{
    public bool IsAvailable => default!;
    public Task<Fido2AssertionResult> AssertAsync(Fido2AssertionParameters parameters, CancellationToken cancellationToken) => throw new NotSupportedException("Use browser sign-in for security keys");
}
