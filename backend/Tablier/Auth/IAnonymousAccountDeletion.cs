using Microsoft.AspNetCore.Identity;
using Tablier.Data;

namespace Tablier.Auth;

internal interface IAnonymousAccountDeletion
{
    Task Delete(UserManager<AppUser> userManager, AppUser user);
}
