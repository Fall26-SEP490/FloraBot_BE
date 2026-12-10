namespace FloraBot.Api.Modules.Identity;

public static class SellerBankInput
{
    public static bool ValidAccount(string value) => value.Length is >= 4 and <= 34 && value.All(char.IsAsciiLetterOrDigit);

}
