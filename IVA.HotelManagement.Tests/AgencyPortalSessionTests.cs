using System.Security.Claims;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Web.Tenancy;
using Xunit;

namespace IVA.HotelManagement.Tests;
public sealed class AgencyPortalSessionTests
{
    [Fact]
    public void SessionIsHonoredOnlyForTheHotelItWasBoundTo()
    {
        var a = Guid.NewGuid(); var b = Guid.NewGuid();
        var principal = AgencyPortalSession.Principal(a, new AgencyUserDto { Id = 1, AgencyId = 42, SecurityStamp = "stamp" });
        Assert.Equal(42, AgencyPortalSession.ResolveAgencyId(principal, a));
        Assert.Null(AgencyPortalSession.ResolveAgencyId(principal, b));
    }
    [Fact]
    public void EmptySessionResolvesToNoAgency()
        => Assert.Null(AgencyPortalSession.ResolveAgencyId(new ClaimsPrincipal(), Guid.NewGuid()));
}
