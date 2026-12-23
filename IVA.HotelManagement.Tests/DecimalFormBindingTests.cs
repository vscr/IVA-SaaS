extern alias WebHost;
using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.Primitives;
using Xunit;
using Binder = WebHost::IVA.HotelManagement.Web.Infrastructure.DecimalFormBinding;

namespace IVA.HotelManagement.Tests;

public sealed class DecimalFormBindingTests
{
    [Theory]
    [InlineData("tr-TR", "404.00", "404")]
    [InlineData("tr-TR", "20.25", "20.25")]
    [InlineData("en-US", "404,00", "404")]
    [InlineData("en-US", "20,25", "20.25")]
    [InlineData("tr-TR", "0.000025", "0.000025")]
    [InlineData("en-US", "-10,5", "-10.5")]
    [InlineData("tr-TR", "1.234,56", null)]
    [InlineData("en-US", "1,234.56", null)]
    [InlineData("tr-TR", "1.000.000", null)]
    [InlineData("en-US", "NaN", null)]
    [InlineData("tr-TR", "1e5", null)]
    [InlineData("en-US", "79228162514264337593543950336", null)]
    [InlineData("tr-TR", "", null)]
    public async Task HtmlNumberAndTurkishTextKeepTheSameAmountAndRejectGroupedOrInvalidInput(string culture, string value, string? expected)
    {
        var context = Context(culture, typeof(decimal), new StringValues(value));
        await new Binder().BindModelAsync(context);
        // The binder sets an unvalidated ModelState entry; MVC validation is a separate stage.
        Assert.Equal(expected != null, context.ModelState.ErrorCount == 0);
        if (expected != null) Assert.Equal(decimal.Parse(expected, CultureInfo.InvariantCulture), Assert.IsType<decimal>(context.Result.Model));
        else
        {
            Assert.False(context.Result.IsModelSet);
            Assert.Equal(Binder.Error, Assert.Single(context.ModelState["Amount"]!.Errors).ErrorMessage);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EmptyNullableIsNullAndDuplicatePostedFieldsAreRejected(bool nullable)
    {
        var context = Context("tr-TR", nullable ? typeof(decimal?) : typeof(decimal), nullable ? new StringValues("") : new StringValues(["10", "20"]));
        await new Binder().BindModelAsync(context);
        Assert.Equal(nullable, context.ModelState.ErrorCount == 0);
        Assert.Equal(nullable, context.Result.IsModelSet); Assert.Null(context.Result.Model);
    }

    private static ModelBindingContext Context(string culture, Type type, StringValues values) => DefaultModelBindingContext.CreateBindingContext(
        new ActionContext(new DefaultHttpContext(), new Microsoft.AspNetCore.Routing.RouteData(), new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor()),
        new FormValueProvider(BindingSource.Form, new FormCollection(new Dictionary<string,StringValues> { ["Amount"] = values }), CultureInfo.GetCultureInfo(culture)),
        new EmptyModelMetadataProvider().GetMetadataForType(type), bindingInfo: null, modelName: "Amount");
}
