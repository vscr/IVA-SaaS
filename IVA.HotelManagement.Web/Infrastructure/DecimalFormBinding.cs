using System.Globalization;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace IVA.HotelManagement.Web.Infrastructure;

// HTML number controls send a dot even on Turkish systems; text controls may send a comma.
// Neither representation may silently become a thousands-grouped amount. JSON keeps its formatter.
public sealed class DecimalFormBinding : IModelBinder
{
    public const string Error = "Geçerli bir sayı girin (örnek: 1234,56). Binlik ayıracı kullanmayın.";
    public Task BindModelAsync(ModelBindingContext context)
    {
        var value = context.ValueProvider.GetValue(context.ModelName);
        if (value == ValueProviderResult.None) return Task.CompletedTask;
        context.ModelState.SetModelValue(context.ModelName, value);
        var text = value.FirstValue?.Trim();
        if (value.Values.Count == 1 && string.IsNullOrEmpty(text) && Nullable.GetUnderlyingType(context.ModelType) == typeof(decimal))
            context.Result = ModelBindingResult.Success(null);
        else if (value.Values.Count == 1 && !string.IsNullOrEmpty(text)
            && decimal.TryParse(text.Replace(',', '.'), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var amount))
            context.Result = ModelBindingResult.Success(amount);
        else context.ModelState.TryAddModelError(context.ModelName, Error);
        return Task.CompletedTask;
    }
}

public sealed class DecimalFormBindingProvider : IModelBinderProvider
{
    public IModelBinder? GetBinder(ModelBinderProviderContext context) =>
        context.BindingInfo.BinderType == null
        && context.BindingInfo.BindingSource?.CanAcceptDataFrom(BindingSource.Body) != true
        && (context.Metadata.ModelType == typeof(decimal) || Nullable.GetUnderlyingType(context.Metadata.ModelType) == typeof(decimal))
            ? new DecimalFormBinding() : null;
}
