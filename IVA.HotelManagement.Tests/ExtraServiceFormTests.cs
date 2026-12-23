using System.ComponentModel.DataAnnotations;
using System.Globalization;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using Xunit;

namespace IVA.HotelManagement.Tests;

public class ExtraServiceFormTests
{
    [Theory]
    [InlineData("0", true)]
    [InlineData("12.35", true)]
    [InlineData("9999999999999999.99", true)]
    [InlineData("-1", false)]
    [InlineData("1.001", false)]
    [InlineData("10000000000000000", false)]
    [InlineData("1,25", false)]
    [InlineData("1,000.25", false)]
    [InlineData("1e2", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("invalid", false)]
    public void PriceRequiresInvariantExactNonnegativeDatabaseAmount(string? text, bool valid)
    {
        foreach (var language in new[] { "tr-TR", "en-US", "ar-SA" })
        {
            var prior = CultureInfo.CurrentCulture;
            try { CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(language); Assert.Equal(valid, ExtraServicePrice.TryParse(text, out _)); }
            finally { CultureInfo.CurrentCulture = prior; }
        }
    }

    [Theory]
    [InlineData("valid", true)]
    [InlineData("blank", false)]
    [InlineData("tr-long", false)]
    [InlineData("name-long", false)]
    [InlineData("description-long", false)]
    [InlineData("icon-long", false)]
    [InlineData("enum", false)]
    [InlineData("sort", false)]
    [InlineData("duplicate-language", false)]
    [InlineData("unsupported-language", false)]
    public void CatalogValidationMatchesStoredLimitsAndLanguages(string change, bool valid)
    {
        var dto = new ExtraServiceDto { PricingType = ExtraServicePricingType.FixedPerReservation,
            Translations = [new() { LanguageCode = "tr", Name = "Transfer" }, new() { LanguageCode = "en", Name = null }] };
        if (change == "blank") dto.Translations[0].Name = " ";
        if (change == "tr-long") dto.Translations[0].Name = new string('x', 101);
        if (change == "name-long") dto.Name = new string('x', 101);
        if (change == "description-long") dto.Description = new string('x', 501);
        if (change == "icon-long") dto.IconClass = new string('x', 101);
        if (change == "enum") dto.PricingType = (ExtraServicePricingType)99;
        if (change == "sort") dto.SortOrder = -1;
        if (change == "duplicate-language") dto.Translations.Add(new() { LanguageCode = "tr", Name = "Duplicate" });
        if (change == "unsupported-language") dto.Translations.Add(new() { LanguageCode = "de", Name = "Other" });
        Assert.Equal(valid, Validator.TryValidateObject(dto, new(dto), new List<ValidationResult>(), true));
    }

    [Fact]
    public void OptionalTranslationMayBeEmptyButDescriptionNeedsNameAndRespectsLimits()
    {
        var dto = new ExtraServiceTranslationDto { LanguageCode = "en", Name = null };
        bool Valid() => Validator.TryValidateObject(dto, new(dto), new List<ValidationResult>(), true);
        Assert.True(Valid()); dto.Description = "Description"; Assert.False(Valid());
        dto.Name = "Name"; Assert.True(Valid()); dto.Name = new string('x', 201); Assert.False(Valid());
        dto.Name = "Name"; dto.Description = new string('x', 501); Assert.False(Valid());
    }
}
