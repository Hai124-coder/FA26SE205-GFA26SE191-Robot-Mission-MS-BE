using System.Security.Cryptography;

namespace RobotMissionMS.Business.Features.Auth.Security;

public sealed class TemporaryPasswordGenerator : ITemporaryPasswordGenerator
{
    private const string Alphabet = "ABCDEFGHJKMNPQRSTUVWXYZabcdefghjkmnpqrstuvwxyz23456789";

    public string Generate()
    {
        Span<char> password = stackalloc char[10];
        while (true)
        {
            for (var index = 0; index < password.Length; index++)
                password[index] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
            var value = new string(password);
            if (value.Any(char.IsLetter) && value.Any(char.IsDigit)) return value;
        }
    }
}
