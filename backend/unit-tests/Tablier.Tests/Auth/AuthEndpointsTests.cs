using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Tablier.Auth;
using Tablier.Data;

namespace Tablier.Tests.Auth;

public class AuthEndpointsTests
{
    [Fact]
    public async Task LoginAnonymously_NotLoggedIn_CreatesAnonymousAccount()
    {
        var userManager = GetMockUserManager();
        var signInManager = GetMockSignInManager();

        var result = await AuthEndpoints.LoginAnonymously(
            NotAuthenticatedPrincipal,
            userManager.Object,
            signInManager.Object,
            PermissiveLimiter(),
            NewHttpContext(),
            NullLogger<AppUser>.Instance
        );

        Assert.IsType<Ok>(result.Result);
        userManager.Verify(manager => manager.CreateAsync(It.Is<AppUser>(p => p.IsAnonymous)));
        signInManager.Verify(manager => manager.SignInAsync(It.Is<AppUser>(p => p.IsAnonymous), isPersistent: true));
    }

    [Fact]
    public async Task LoginAnonymously_LoggedIn_ReturnsBadRequest()
    {
        var userManager = GetMockUserManager();
        var signInManager = GetMockSignInManager();

        var result = await AuthEndpoints.LoginAnonymously(
            AnonymousPrincipal1,
            userManager.Object,
            signInManager.Object,
            PermissiveLimiter(),
            NewHttpContext(),
            NullLogger<AppUser>.Instance
        );

        Assert.IsType<BadRequest<IdentityResult>>(result.Result);
        userManager.Verify(manager => manager.CreateAsync(It.IsAny<AppUser>()), Times.Never);
        signInManager.Verify(manager => manager.SignInAsync(It.IsAny<AppUser>(), isPersistent: true), Times.Never);
    }

    [Fact]
    public async Task LoginAnonymously_FailedToCreateUser_ReturnsBadRequest()
    {
        var userManager = GetMockUserManager();
        var signInManager = GetMockSignInManager();
        userManager
            .Setup(m => m.CreateAsync(It.IsAny<AppUser>()))
            .ReturnsAsync(IdentityResult.Failed(new IdentityError { Code = "test_error" }));

        var result = await AuthEndpoints.LoginAnonymously(
            NotAuthenticatedPrincipal,
            userManager.Object,
            signInManager.Object,
            PermissiveLimiter(),
            NewHttpContext(),
            NullLogger<AppUser>.Instance
        );

        Assert.IsType<BadRequest<IdentityResult>>(result.Result);
        userManager.Verify(manager => manager.CreateAsync(It.IsAny<AppUser>()));
        signInManager.Verify(manager => manager.SignInAsync(It.IsAny<AppUser>(), isPersistent: true), Times.Never);
    }

    [Fact]
    public async Task LoginAnonymously_LimiterExhausted_ReturnsTooManyRequestsAndCreatesNoUser()
    {
        var userManager = GetMockUserManager();
        var signInManager = GetMockSignInManager();

        var result = await AuthEndpoints.LoginAnonymously(
            NotAuthenticatedPrincipal,
            userManager.Object,
            signInManager.Object,
            ExhaustedLimiter(),
            NewHttpContext(),
            NullLogger<AppUser>.Instance
        );

        var statusResult = Assert.IsType<StatusCodeHttpResult>(result.Result);
        Assert.Equal(StatusCodes.Status429TooManyRequests, statusResult.StatusCode);
        userManager.Verify(manager => manager.CreateAsync(It.IsAny<AppUser>()), Times.Never);
        signInManager.Verify(manager => manager.SignInAsync(It.IsAny<AppUser>(), isPersistent: true), Times.Never);
    }

    // `SignIn` covers three intents that differ only by state the caller cannot see — whether the
    // email is already on record, and what kind of session they hold. The cases below are the whole
    // truth table; the one that earns the endpoint its shape is
    // `SignIn_AnonymousUnknownEmail_UpgradesAccountInPlace`, which is what stops a register button
    // from destroying an anonymous player's games.

    [Fact]
    public async Task SignIn_LoggedOutKnownEmailCorrectPassword_SignsInExistingAccount()
    {
        var userManager = GetMockUserManager();
        var signInManager = GetMockSignInManager();

        var result = await AuthEndpoints.SignIn(
            NotAuthenticatedPrincipal,
            userManager.Object,
            signInManager.Object,
            PermissiveLimiter(),
            NewHttpContext(),
            new AuthEndpoints.RegisterRequest("test@test.com", "user", "P@ssw0rd"),
            CreateAccountDeletion(),
            NullLogger<AppUser>.Instance
        );

        Assert.IsType<Ok>(result.Result);
        userManager.Verify(manager => manager.CreateAsync(It.IsAny<AppUser>(), It.IsAny<string>()), Times.Never);
        userManager.Verify(manager => manager.DeleteAsync(It.IsAny<AppUser>()), Times.Never);

        // lockoutOnFailure: true — without it a wrong password costs an attacker nothing
        signInManager.Verify(manager =>
            manager.CheckPasswordSignInAsync(
                It.Is<AppUser>(u => u.Email == "test@test.com"),
                "P@ssw0rd",
                lockoutOnFailure: true
            )
        );
        userManager.Verify(manager => manager.CheckPasswordAsync(It.IsAny<AppUser>(), It.IsAny<string>()), Times.Never);
        signInManager.Verify(manager =>
            manager.SignInAsync(It.Is<AppUser>(u => u.Email == "test@test.com"), isPersistent: true)
        );
    }

    [Fact]
    public async Task SignIn_KnownEmailLockedOut_ReturnsForbid()
    {
        var userManager = GetMockUserManager();
        var signInManager = GetMockSignInManager();
        signInManager
            .Setup(m => m.CheckPasswordSignInAsync(It.IsAny<AppUser>(), It.IsAny<string>(), lockoutOnFailure: true))
            .ReturnsAsync(SignInResult.LockedOut);

        var result = await AuthEndpoints.SignIn(
            NotAuthenticatedPrincipal,
            userManager.Object,
            signInManager.Object,
            PermissiveLimiter(),
            NewHttpContext(),
            new AuthEndpoints.RegisterRequest("test@test.com", "user", "P@ssw0rd"),
            CreateAccountDeletion(),
            NullLogger<AppUser>.Instance
        );

        // A locked-out account is indistinguishable from a wrong password to the caller, which is
        // deliberate — it keeps the endpoint from confirming that an email is registered.
        Assert.IsType<ForbidHttpResult>(result.Result);
        signInManager.Verify(manager => manager.SignInAsync(It.IsAny<AppUser>(), isPersistent: true), Times.Never);
    }

    [Fact]
    public async Task SignIn_KnownEmailWrongPassword_ReturnsForbid()
    {
        var userManager = GetMockUserManager();
        var signInManager = GetMockSignInManager();

        var result = await AuthEndpoints.SignIn(
            NotAuthenticatedPrincipal,
            userManager.Object,
            signInManager.Object,
            PermissiveLimiter(),
            NewHttpContext(),
            new AuthEndpoints.RegisterRequest("test@test.com", "user", "P@ssw"),
            CreateAccountDeletion(),
            NullLogger<AppUser>.Instance
        );

        Assert.IsType<ForbidHttpResult>(result.Result);
        signInManager.Verify(manager => manager.SignInAsync(It.IsAny<AppUser>(), isPersistent: true), Times.Never);
    }

    [Fact]
    public async Task SignIn_AnonymousKnownEmailWrongPassword_KeepsAnonymousAccount()
    {
        var userManager = GetMockUserManager();
        var signInManager = GetMockSignInManager();

        var result = await AuthEndpoints.SignIn(
            AnonymousPrincipal1,
            userManager.Object,
            signInManager.Object,
            PermissiveLimiter(),
            NewHttpContext(),
            new AuthEndpoints.RegisterRequest("test@test.com", "user", "P@ssw"),
            CreateAccountDeletion(),
            NullLogger<AppUser>.Instance
        );

        Assert.IsType<ForbidHttpResult>(result.Result);
        userManager.Verify(manager => manager.DeleteAsync(It.IsAny<AppUser>()), Times.Never);
        signInManager.Verify(manager => manager.SignInAsync(It.IsAny<AppUser>(), isPersistent: true), Times.Never);
    }

    [Fact]
    public async Task SignIn_LoggedOutUnknownEmail_CreatesPermanentAccountAndSignsIn()
    {
        var userManager = GetMockUserManager();
        var signInManager = GetMockSignInManager();

        var result = await AuthEndpoints.SignIn(
            NotAuthenticatedPrincipal,
            userManager.Object,
            signInManager.Object,
            PermissiveLimiter(),
            NewHttpContext(),
            new AuthEndpoints.RegisterRequest("new@test.com", "user", "P@ssw0rd"),
            CreateAccountDeletion(),
            NullLogger<AppUser>.Instance
        );

        Assert.IsType<Ok>(result.Result);
        userManager.Verify(manager =>
            manager.CreateAsync(
                It.Is<AppUser>(u => u.Email == "new@test.com" && !u.IsAnonymous && u.LockoutEnabled),
                "P@ssw0rd"
            )
        );
        signInManager.Verify(manager =>
            manager.SignInAsync(It.Is<AppUser>(u => u.Email == "new@test.com"), isPersistent: true)
        );
    }

    [Fact]
    public async Task SignIn_LoggedOutUnknownEmailLimiterExhausted_ReturnsTooManyRequestsAndCreatesNoUser()
    {
        var userManager = GetMockUserManager();
        var signInManager = GetMockSignInManager();

        var result = await AuthEndpoints.SignIn(
            NotAuthenticatedPrincipal,
            userManager.Object,
            signInManager.Object,
            ExhaustedLimiter(),
            NewHttpContext(),
            new AuthEndpoints.RegisterRequest("new@test.com", "user", "P@ssw0rd"),
            CreateAccountDeletion(),
            NullLogger<AppUser>.Instance
        );

        var statusResult = Assert.IsType<StatusCodeHttpResult>(result.Result);
        Assert.Equal(StatusCodes.Status429TooManyRequests, statusResult.StatusCode);
        userManager.Verify(manager => manager.CreateAsync(It.IsAny<AppUser>(), It.IsAny<string>()), Times.Never);
        signInManager.Verify(manager => manager.SignInAsync(It.IsAny<AppUser>(), isPersistent: true), Times.Never);
    }

    [Fact]
    public async Task SignIn_KnownEmailLimiterExhausted_SignsInBecauseTheLimiterOnlyGuardsAccountCreation()
    {
        var userManager = GetMockUserManager();
        var signInManager = GetMockSignInManager();

        var result = await AuthEndpoints.SignIn(
            NotAuthenticatedPrincipal,
            userManager.Object,
            signInManager.Object,
            ExhaustedLimiter(),
            NewHttpContext(),
            new AuthEndpoints.RegisterRequest("test@test.com", "user", "P@ssw0rd"),
            CreateAccountDeletion(),
            NullLogger<AppUser>.Instance
        );

        Assert.IsType<Ok>(result.Result);
        signInManager.Verify(manager =>
            manager.SignInAsync(It.Is<AppUser>(u => u.Email == "test@test.com"), isPersistent: true)
        );
    }

    [Fact]
    public async Task SignIn_AnonymousUnknownEmailLimiterExhausted_UpgradesInPlaceBecauseUpgradingCreatesNoAccount()
    {
        var userManager = GetMockUserManager();
        var signInManager = GetMockSignInManager();

        var result = await AuthEndpoints.SignIn(
            AnonymousPrincipal1,
            userManager.Object,
            signInManager.Object,
            ExhaustedLimiter(),
            NewHttpContext(),
            new AuthEndpoints.RegisterRequest("email@contoso.co", "user", "P@ssw0rd"),
            CreateAccountDeletion(),
            NullLogger<AppUser>.Instance
        );

        Assert.IsType<Ok>(result.Result);
        userManager.Verify(manager =>
            manager.UpdateAsync(It.Is<AppUser>(u => u.Email == "email@contoso.co" && !u.IsAnonymous))
        );
    }

    [Fact]
    public async Task SignIn_LoggedOutUnknownEmailCreateFails_ReturnsBadRequest()
    {
        var userManager = GetMockUserManager();
        var signInManager = GetMockSignInManager();

        var result = await AuthEndpoints.SignIn(
            NotAuthenticatedPrincipal,
            userManager.Object,
            signInManager.Object,
            PermissiveLimiter(),
            NewHttpContext(),
            new AuthEndpoints.RegisterRequest("new@test.com", "user", "P@ssw"),
            CreateAccountDeletion(),
            NullLogger<AppUser>.Instance
        );

        Assert.IsType<BadRequest<IdentityResult>>(result.Result);
        signInManager.Verify(manager => manager.SignInAsync(It.IsAny<AppUser>(), isPersistent: true), Times.Never);
    }

    [Fact]
    public async Task SignIn_AnonymousUnknownEmail_UpgradesAccountInPlace()
    {
        var userManager = GetMockUserManager();
        var signInManager = GetMockSignInManager();

        var result = await AuthEndpoints.SignIn(
            AnonymousPrincipal1,
            userManager.Object,
            signInManager.Object,
            PermissiveLimiter(),
            NewHttpContext(),
            new AuthEndpoints.RegisterRequest("email@contoso.co", "user", "P@ssw0rd"),
            CreateAccountDeletion(),
            NullLogger<AppUser>.Instance
        );

        Assert.IsType<Ok>(result.Result);
        signInManager.Verify(
            manager => manager.RefreshSignInAsync(It.Is<AppUser>(u => u.Id == AnonymousUser1)),
            Times.Once
        );
        userManager.Verify(manager => manager.AddPasswordAsync(It.IsAny<AppUser>(), "P@ssw0rd"));

        userManager.Verify(manager =>
            manager.UpdateAsync(
                It.Is<AppUser>(u => u.Email == "email@contoso.co" && !u.IsAnonymous && u.LockoutEnabled)
            )
        );

        userManager.Verify(manager => manager.DeleteAsync(It.IsAny<AppUser>()), Times.Never);
        userManager.Verify(manager => manager.CreateAsync(It.IsAny<AppUser>(), It.IsAny<string>()), Times.Never);
        signInManager.Verify(manager => manager.SignInAsync(It.IsAny<AppUser>(), isPersistent: true), Times.Never);
    }

    [Fact]
    public async Task SignIn_AnonymousUnknownEmailWithShortPassword_ReturnsBadRequest()
    {
        var userManager = GetMockUserManager();
        var signInManager = GetMockSignInManager();

        var result = await AuthEndpoints.SignIn(
            AnonymousPrincipal1,
            userManager.Object,
            signInManager.Object,
            PermissiveLimiter(),
            NewHttpContext(),
            new AuthEndpoints.RegisterRequest("email@contoso.co", "user", "P@ssw"),
            CreateAccountDeletion(),
            NullLogger<AppUser>.Instance
        );

        Assert.IsType<BadRequest<IdentityResult>>(result.Result);
        signInManager.Verify(manager => manager.RefreshSignInAsync(It.IsAny<AppUser>()), Times.Never);
        userManager.Verify(manager => manager.AddPasswordAsync(It.IsAny<AppUser>(), "P@ssw"));
        userManager.Verify(manager => manager.UpdateAsync(It.IsAny<AppUser>()), Times.Never);
        signInManager.Verify(manager => manager.SignInAsync(It.IsAny<AppUser>(), isPersistent: true), Times.Never);
    }

    [Fact]
    public async Task SignIn_AnonymousUnknownEmailWithBadEmail_ReturnsBadRequest()
    {
        var userManager = GetMockUserManager();
        var signInManager = GetMockSignInManager();

        var result = await AuthEndpoints.SignIn(
            AnonymousPrincipal1,
            userManager.Object,
            signInManager.Object,
            PermissiveLimiter(),
            NewHttpContext(),
            new AuthEndpoints.RegisterRequest("bad_mail", "user", "P@ssw0rd"),
            CreateAccountDeletion(),
            NullLogger<AppUser>.Instance
        );

        Assert.IsType<BadRequest<IdentityResult>>(result.Result);
        signInManager.Verify(manager => manager.RefreshSignInAsync(It.IsAny<AppUser>()), Times.Never);
        userManager.Verify(manager => manager.AddPasswordAsync(It.IsAny<AppUser>(), "P@ssw0rd"));
        userManager.Verify(manager => manager.UpdateAsync(It.IsAny<AppUser>()));
        signInManager.Verify(manager => manager.SignInAsync(It.IsAny<AppUser>(), isPersistent: true), Times.Never);
    }

    [Fact]
    public async Task SignIn_AnonymousKnownEmailCorrectPassword_DeletesAnonymousAndSignsInExisting()
    {
        var userManager = GetMockUserManager();
        var signInManager = GetMockSignInManager();

        var result = await AuthEndpoints.SignIn(
            AnonymousPrincipal1,
            userManager.Object,
            signInManager.Object,
            PermissiveLimiter(),
            NewHttpContext(),
            new AuthEndpoints.RegisterRequest("test@test.com", "user", "P@ssw0rd"),
            CreateAccountDeletion(),
            NullLogger<AppUser>.Instance
        );

        Assert.IsType<Ok>(result.Result);
        userManager.Verify(manager => manager.AddPasswordAsync(It.IsAny<AppUser>(), It.IsAny<string>()), Times.Never);
        userManager.Verify(manager => manager.UpdateAsync(It.IsAny<AppUser>()), Times.Never);
        userManager.Verify(manager => manager.DeleteAsync(It.Is<AppUser>(u => u.Id == AnonymousUser1)));
        signInManager.Verify(manager =>
            manager.SignInAsync(It.Is<AppUser>(u => u.Email == "test@test.com"), isPersistent: true)
        );
    }

    [Fact]
    public async Task SignIn_PermanentSessionUnknownEmail_ReturnsBadRequestWithoutCreatingAccount()
    {
        var userManager = GetMockUserManager();
        var signInManager = GetMockSignInManager();

        var result = await AuthEndpoints.SignIn(
            PermanentPrincipal,
            userManager.Object,
            signInManager.Object,
            PermissiveLimiter(),
            NewHttpContext(),
            new AuthEndpoints.RegisterRequest("new@test.com", "user", "P@ssw0rd"),
            CreateAccountDeletion(),
            NullLogger<AppUser>.Instance
        );

        // There is nothing to sign into and nothing to upgrade, so creating an account here would
        // only leave the caller signed in as someone else, with the account they arrived with
        // reachable again only by logging out.
        Assert.IsType<BadRequest<IdentityResult>>(result.Result);
        userManager.Verify(manager => manager.CreateAsync(It.IsAny<AppUser>(), It.IsAny<string>()), Times.Never);
        userManager.Verify(manager => manager.AddPasswordAsync(It.IsAny<AppUser>(), It.IsAny<string>()), Times.Never);
        userManager.Verify(manager => manager.UpdateAsync(It.IsAny<AppUser>()), Times.Never);
        userManager.Verify(manager => manager.DeleteAsync(It.IsAny<AppUser>()), Times.Never);
        signInManager.Verify(manager => manager.SignInAsync(It.IsAny<AppUser>(), isPersistent: true), Times.Never);
    }

    [Fact]
    public async Task SignIn_PermanentSessionKnownEmail_StillSignsInThatAccount()
    {
        var userManager = GetMockUserManager();
        var signInManager = GetMockSignInManager();

        var result = await AuthEndpoints.SignIn(
            PermanentPrincipal,
            userManager.Object,
            signInManager.Object,
            PermissiveLimiter(),
            NewHttpContext(),
            new AuthEndpoints.RegisterRequest("test@test.com", "user", "P@ssw0rd"),
            CreateAccountDeletion(),
            NullLogger<AppUser>.Instance
        );

        // Only account *creation* is barred from a permanent session — switching to an account that
        // exists is still an ordinary sign-in, and still costs a password check.
        Assert.IsType<Ok>(result.Result);
        signInManager.Verify(manager =>
            manager.CheckPasswordSignInAsync(
                It.Is<AppUser>(u => u.Email == "test@test.com"),
                "P@ssw0rd",
                lockoutOnFailure: true
            )
        );
        signInManager.Verify(manager =>
            manager.SignInAsync(It.Is<AppUser>(u => u.Email == "test@test.com"), isPersistent: true)
        );
        userManager.Verify(manager => manager.DeleteAsync(It.IsAny<AppUser>()), Times.Never);
    }

    [Fact]
    public async Task GetCurrentUser_NotLoggedIn_ReturnsUnauthorized()
    {
        var userManager = GetMockUserManager();

        var result = await AuthEndpoints.GetCurrentUser(new ClaimsPrincipal(new ClaimsIdentity()), userManager.Object);

        Assert.IsType<UnauthorizedHttpResult>(result.Result);
    }

    [Fact]
    public async Task GetCurrentUser_LoggedInAsNonExistentUser_ReturnsUnauthorized()
    {
        var userManager = GetMockUserManager();

        var result = await AuthEndpoints.GetCurrentUser(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString())])),
            userManager.Object
        );

        Assert.IsType<UnauthorizedHttpResult>(result.Result);
    }

    [Fact]
    public async Task GetCurrentUser_LoggedIn_ReturnsInfo()
    {
        var userManager = GetMockUserManager();

        var result = await AuthEndpoints.GetCurrentUser(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, AnonymousUser1)])),
            userManager.Object
        );

        Assert.IsType<Ok<AuthEndpoints.UserDto>>(result.Result);
        var user = ((Ok<AuthEndpoints.UserDto>)result.Result).Value;
        var storedUser = await userManager.Object.GetUserAsync(AnonymousPrincipal1);
        Assert.NotNull(storedUser);
        Assert.Equal(
            new AuthEndpoints.UserDto(AnonymousUser1, Email: null, storedUser.UserName, IsAnonymous: true),
            user
        );
        Assert.NotEqual(user?.UserId, user?.UserName);
    }

    [Fact]
    public async Task GetCurrentUser_LoggedInAsPermanent_ReturnsEmailAndUserName()
    {
        var userManager = GetMockUserManager();

        var result = await AuthEndpoints.GetCurrentUser(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, PermanentUser)])),
            userManager.Object
        );

        Assert.IsType<Ok<AuthEndpoints.UserDto>>(result.Result);
        var user = ((Ok<AuthEndpoints.UserDto>)result.Result).Value;
        Assert.Equal(new AuthEndpoints.UserDto(PermanentUser, "test@test.com", "test user", IsAnonymous: false), user);
    }

    [Fact]
    public async Task Logout_LoggedInAsAnonymous_DeletesAccount()
    {
        var userManager = GetMockUserManager();
        var signInManager = GetMockSignInManager();

        await AuthEndpoints.Logout(
            AnonymousPrincipal1,
            userManager.Object,
            signInManager.Object,
            CreateAccountDeletion(),
            NullLogger<AppUser>.Instance
        );

        userManager.Verify(manager => manager.DeleteAsync(It.IsAny<AppUser>()));
        signInManager.Verify(manager => manager.SignOutAsync());
    }

    [Fact]
    public async Task Logout_LoggedInAsPermanent_DoesNotDeleteAccount()
    {
        var userManager = GetMockUserManager();
        var signInManager = GetMockSignInManager();

        await AuthEndpoints.Logout(
            PermanentPrincipal,
            userManager.Object,
            signInManager.Object,
            CreateAccountDeletion(),
            NullLogger<AppUser>.Instance
        );

        userManager.Verify(manager => manager.DeleteAsync(It.IsAny<AppUser>()), Times.Never);
        signInManager.Verify(manager => manager.SignOutAsync());
    }

    [Fact]
    public async Task Logout_NotLoggedIn_NothingHappens()
    {
        var userManager = GetMockUserManager();
        var signInManager = GetMockSignInManager();

        await AuthEndpoints.Logout(
            NotAuthenticatedPrincipal,
            userManager.Object,
            signInManager.Object,
            CreateAccountDeletion(),
            NullLogger<AppUser>.Instance
        );

        userManager.Verify(manager => manager.DeleteAsync(It.IsAny<AppUser>()), Times.Never);
        signInManager.Verify(manager => manager.SignOutAsync());
    }

    private static IAnonymousAccountDeletion CreateAccountDeletion()
    {
        var deletion = new Mock<IAnonymousAccountDeletion>();
        deletion
            .Setup(d => d.Delete(It.IsAny<UserManager<AppUser>>(), It.IsAny<AppUser>()))
            .Returns((UserManager<AppUser> manager, AppUser user) => manager.DeleteAsync(user));
        return deletion.Object;
    }

    private static Mock<UserManager<AppUser>> GetMockUserManager()
    {
        var mock = new Mock<UserManager<AppUser>>(
            new Mock<IUserStore<AppUser>>().Object,
#pragma warning disable CS8625 // Cannot convert null literal to non-nullable reference type.
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null
        );
#pragma warning restore CS8625 // Cannot convert null literal to non-nullable reference type.

        var permanentUser = new AppUser
        {
            Id = PermanentUser,
            UserName = "test user",
            Email = "test@test.com",
            IsAnonymous = false,
        };

        SetupGetUser(
            mock,
            AnonymousUser1,
            new AppUser
            {
                Id = AnonymousUser1,
                UserName = Guid.NewGuid().ToString(),
                IsAnonymous = true,
            }
        );
        SetupGetUser(
            mock,
            AnonymousUser2,
            new AppUser
            {
                Id = AnonymousUser2,
                UserName = Guid.NewGuid().ToString(),
                IsAnonymous = true,
            }
        );
        SetupGetUser(mock, PermanentUser, permanentUser);
        mock.Setup(m => m.FindByEmailAsync("test@test.com")).ReturnsAsync(permanentUser);

        mock.Setup(m => m.CreateAsync(It.IsAny<AppUser>())).ReturnsAsync(IdentityResult.Success);
        mock.Setup(m => m.CreateAsync(It.IsAny<AppUser>(), It.Is<string>(s => s.Length >= 6)))
            .ReturnsAsync(IdentityResult.Success);
        mock.Setup(m => m.CreateAsync(It.IsAny<AppUser>(), It.Is<string>(s => s.Length < 6)))
            .ReturnsAsync(IdentityResult.Failed(new IdentityError { Code = "password_short" }));
        mock.Setup(m => m.AddPasswordAsync(It.IsAny<AppUser>(), It.Is<string>(s => s.Length >= 6)))
            .ReturnsAsync(IdentityResult.Success);
        mock.Setup(m => m.AddPasswordAsync(It.IsAny<AppUser>(), It.Is<string>(s => s.Length < 6)))
            .ReturnsAsync(IdentityResult.Failed(new IdentityError { Code = "password_short" }));
        mock.Setup(m => m.UpdateAsync(It.Is<AppUser>(u => u.Email == "bad_mail")))
            .ReturnsAsync(IdentityResult.Failed(new IdentityError { Code = "email_invalid" }));
        mock.Setup(m => m.UpdateAsync(It.Is<AppUser>(u => u.Email != "bad_mail"))).ReturnsAsync(IdentityResult.Success);
        return mock;
    }

    private static void SetupGetUser(Mock<UserManager<AppUser>> mock, string userId, AppUser user) =>
        mock.Setup(m => m.GetUserAsync(It.Is<ClaimsPrincipal>(p => p.HasClaim(ClaimTypes.NameIdentifier, userId))))
            .ReturnsAsync(user);

    private static Mock<SignInManager<AppUser>> GetMockSignInManager()
    {
        var mock = new Mock<SignInManager<AppUser>>(
            GetMockUserManager().Object,
            new Mock<IHttpContextAccessor>().Object,
            new Mock<IUserClaimsPrincipalFactory<AppUser>>().Object,
#pragma warning disable CS8625 // Cannot convert null literal to non-nullable reference type.
            null,
            null,
            null,
            null
        );
#pragma warning restore CS8625 // Cannot convert null literal to non-nullable reference type.

        // The password check goes through SignInManager, not UserManager, so that failures count
        // towards lockout. `lockoutOnFailure` is matched explicitly: passing false here would still
        // authenticate correctly and silently drop the rate limiting.
        mock.Setup(m => m.CheckPasswordSignInAsync(It.IsAny<AppUser>(), "P@ssw0rd", lockoutOnFailure: true))
            .ReturnsAsync(SignInResult.Success);
        mock.Setup(m =>
                m.CheckPasswordSignInAsync(
                    It.IsAny<AppUser>(),
                    It.Is<string>(s => s != "P@ssw0rd"),
                    lockoutOnFailure: true
                )
            )
            .ReturnsAsync(SignInResult.Failed);
        return mock;
    }

    private static AccountCreationLimiter PermissiveLimiter() =>
        new(new RateLimits.LimitOptions { PermitLimit = 1000, Window = TimeSpan.FromMinutes(5) });

    private static AccountCreationLimiter ExhaustedLimiter() =>
        new(new RateLimits.LimitOptions { PermitLimit = 0, Window = TimeSpan.FromMinutes(5) });

    private static HttpContext NewHttpContext() => new DefaultHttpContext();

    private const string AnonymousUser1 = "4139F1EA-4901-4253-A391-021FAA001677";
    private const string AnonymousUser2 = "D0A6B608-AE28-4AAF-BC4B-D25D6E93187A";
    private const string PermanentUser = "D1BC7D14-5B53-4508-8784-15A678021C1F";

    private static readonly ClaimsPrincipal NotAuthenticatedPrincipal = new(new ClaimsIdentity());

    private static readonly ClaimsPrincipal AnonymousPrincipal1 = new(
        new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, AnonymousUser1)])
    );

    private static readonly ClaimsPrincipal AnonymousPrincipal2 = new(
        new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, AnonymousUser2)])
    );

    private static readonly ClaimsPrincipal PermanentPrincipal = new(
        new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, PermanentUser)])
    );
}
