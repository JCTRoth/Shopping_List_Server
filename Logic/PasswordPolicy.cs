using ShoppingListServer.Exceptions;
using ShoppingListServer.Models;

namespace ShoppingListServer.Logic
{
    /// <summary>
    /// Shared password rules. Keeping the limits in one place prevents an
    /// endpoint from hashing a null/empty password or a multi-megabyte string.
    /// </summary>
    public static class PasswordPolicy
    {
        public const int MinLength = 8;
        public const int MaxLength = 256;

        public static bool IsValid(string password)
        {
            return !string.IsNullOrWhiteSpace(password)
                && password.Length >= MinLength
                && password.Length <= MaxLength;
        }

        public static void EnsureValid(string password)
        {
            if (!IsValid(password))
            {
                throw new BadRequestException(StatusMessages.PasswordInvalid);
            }
        }
    }
}
