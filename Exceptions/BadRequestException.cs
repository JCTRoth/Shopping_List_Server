using System;
using ShoppingListServer.Models;

namespace ShoppingListServer.Exceptions
{
    /// <summary>
    /// A client error that is safe to return to the caller. The global exception
    /// handler maps it to HTTP 400.
    /// </summary>
    public class BadRequestException : Exception
    {
        public BadRequestException(string clientMessage = null)
            : base(clientMessage ?? StatusMessages.InvalidRequest)
        {
            ClientMessage = clientMessage ?? StatusMessages.InvalidRequest;
        }

        public string ClientMessage { get; }
    }
}
