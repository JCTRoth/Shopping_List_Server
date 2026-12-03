using System;
using ShoppingListServer.Models;

namespace ShoppingListServer.Exceptions
{
    /// <summary>
    /// A social sign-in token was missing, invalid, expired, or belonged to a
    /// different account. The global exception handler maps it to HTTP 401.
    /// </summary>
    public class AccountAuthenticationFailedException : Exception
    {
        public AccountAuthenticationFailedException()
            : base(StatusMessages.AccountAuthenticationFailed)
        {
        }
    }
}
