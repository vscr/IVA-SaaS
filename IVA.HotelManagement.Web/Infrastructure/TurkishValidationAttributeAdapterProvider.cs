using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc.DataAnnotations;
using Microsoft.Extensions.Localization;

namespace IVA.HotelManagement.Web.Infrastructure;

// MVC also generates Required attributes for nonnullable value types (dates, amounts, enums).
// Keep explicit field messages; translate the framework's default client-side message.
public sealed class TurkishValidationAttributeAdapterProvider : IValidationAttributeAdapterProvider
{
    private readonly ValidationAttributeAdapterProvider _fallback = new();

    public IAttributeAdapter? GetAttributeAdapter(ValidationAttribute attribute, IStringLocalizer? stringLocalizer)
    {
        if (attribute is RequiredAttribute required && required.ErrorMessage is null
            && required.ErrorMessageResourceName is null && required.ErrorMessageResourceType is null)
            attribute = new RequiredAttribute { AllowEmptyStrings = required.AllowEmptyStrings, ErrorMessage = "{0} zorunludur." };
        return _fallback.GetAttributeAdapter(attribute, stringLocalizer);
    }
}
