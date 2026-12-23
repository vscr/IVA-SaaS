namespace IVA.HotelManagement.Web.Security;

// Applies to new passwords, never to verification of an existing password hash.
public static class PasswordPolicy
{
    public const int MinimumLength = 12;
    public const string LengthError = "Şifre en az 12 karakter olmalıdır.";
    public const string Help = "En az 12 karakter; büyük harf, küçük harf ve rakam içermelidir.";
}
