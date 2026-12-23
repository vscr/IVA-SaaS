using IVA.HotelManagement.Web.Controllers.Admin;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class ChannexControllerContractTests
{
    [Fact]
    public void RoomTypesGetIsReadOnlyAndEveryMutationIsAntiforgeryProtectedPost()
    {
        var controller = typeof(ChannexController);
        var read = controller.GetMethod(nameof(ChannexController.RoomTypes))!;
        Assert.NotNull(Attribute.GetCustomAttribute(read, typeof(HttpGetAttribute)));
        Assert.Null(Attribute.GetCustomAttribute(read, typeof(HttpPostAttribute)));

        foreach (var name in new[]
        {
            nameof(ChannexController.InitializeRoomTypes),
            nameof(ChannexController.CreateRoomType), nameof(ChannexController.RenameRoomType),
            nameof(ChannexController.RepairRoomType), nameof(ChannexController.BindPendingRoomType),
            nameof(ChannexController.AddRoomTypeMember), nameof(ChannexController.RemoveRoomTypeMember),
            nameof(ChannexController.DeleteRoomType)
        })
        {
            var action = controller.GetMethod(name)!;
            Assert.NotNull(Attribute.GetCustomAttribute(action, typeof(HttpPostAttribute)));
            Assert.NotNull(Attribute.GetCustomAttribute(action, typeof(ValidateAntiForgeryTokenAttribute)));
        }
    }

    [Fact]
    public void HotelPanelCannotEnterTheChannexConnection()
    {
        Assert.Null(typeof(ChannexController).GetMethod("Connect"));
        Assert.Null(typeof(ChannexController).GetMethod("TestConnection"));
    }
}
