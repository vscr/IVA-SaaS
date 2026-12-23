using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Web.Controllers.Admin;
using IVA.HotelManagement.Web.Tenancy;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class PersonnelControllerPolicyTests
{
    private static readonly Guid A = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
    private static readonly Guid B = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");

    [Fact]
    public void EveryMutationRequiresPostAndAntiforgery()
    {
        Assert.NotNull(Attribute.GetCustomAttribute(typeof(PersonnelController), typeof(AuthorizeAttribute)));
        Assert.Equal("Admin/Personnel", Assert.IsType<RouteAttribute>(
            Attribute.GetCustomAttribute(typeof(PersonnelController), typeof(RouteAttribute))).Template);
        foreach (var name in new[] { nameof(PersonnelController.Add), nameof(PersonnelController.SetRole), nameof(PersonnelController.SetActive), nameof(PersonnelController.Delete) })
        {
            var action = typeof(PersonnelController).GetMethod(name)!;
            Assert.NotNull(action.GetCustomAttributes(typeof(HttpPostAttribute), false).SingleOrDefault());
            Assert.NotNull(action.GetCustomAttributes(typeof(ValidateAntiForgeryTokenAttribute), false).SingleOrDefault());
        }
    }

    [Theory]
    [InlineData(TenantRole.Staff, false, true, false)]
    [InlineData(TenantRole.Administrator, false, true, false)]
    [InlineData(TenantRole.Agency, false, true, false)]
    [InlineData(TenantRole.Owner, true, true, false)]
    [InlineData(TenantRole.Owner, false, false, false)]
    [InlineData(TenantRole.Owner, false, true, true)]
    public async Task NonOwnerOrWrongHostCannotReachListOrMutations(
        TenantRole role, bool platform, bool hostingEnabled, bool wrongTenant)
    {
        var request = new TenantRequest();
        request.Resolve(new TenantIdentity(wrongTenant ? B : A, "host", "Hotel"));
        if (platform) request.MarkPlatform();
        var context = new TestContext(A, role);
        var controller = new PersonnelController(null!, context, request,
            Options.Create(new TenantHostingOptions { EnableMultiTenantHosting = hostingEnabled }));

        Assert.IsType<NotFoundResult>(await controller.Index(default));
        Assert.IsType<NotFoundResult>(await controller.Add(new AddPersonnelForm
            { FullName = "Test", Email = "test@example.com", Role = TenantRole.Staff }, default));
        Assert.IsType<NotFoundResult>(await controller.SetRole("target", TenantRole.Staff, default));
        Assert.IsType<NotFoundResult>(await controller.SetActive("target", false, default));
        Assert.IsType<NotFoundResult>(await controller.Delete("target", default));
    }

    private sealed record TestContext(Guid Id, TenantRole CurrentRole) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "test", "Test Hotel");
        public TenantRole? Role => CurrentRole;
        public string? UserId => "actor";
    }
}
