using System;
using System.Text.Json;
using Newtonsoft.Json;
using ShoppingListServer.Exceptions;
using ShoppingListServer.Models;

namespace ShoppingListServer.Helpers
{
    /// <summary>
    /// Deserializes the loosely typed <c>[FromBody] object</c> payloads used by
    /// the existing clients. A missing body, a JSON null, or malformed JSON is
    /// reported as a 400 instead of surfacing as a NullReferenceException/500.
    /// </summary>
    public static class RequestJson
    {
        public static T Deserialize<T>(object body) where T : class
        {
            if (body == null)
            {
                throw new BadRequestException(StatusMessages.InvalidRequest);
            }

            string json;
            if (body is JsonElement element)
            {
                if (element.ValueKind == JsonValueKind.Null || element.ValueKind == JsonValueKind.Undefined)
                {
                    throw new BadRequestException(StatusMessages.InvalidRequest);
                }

                json = element.GetRawText();
            }
            else
            {
                json = body.ToString();
            }

            if (string.IsNullOrWhiteSpace(json) || json == "null")
            {
                throw new BadRequestException(StatusMessages.InvalidRequest);
            }

            try
            {
                return JsonConvert.DeserializeObject<T>(json)
                    ?? throw new BadRequestException(StatusMessages.InvalidRequest);
            }
            catch (Newtonsoft.Json.JsonException)
            {
                throw new BadRequestException(StatusMessages.InvalidRequest);
            }
        }

        public static string DeserializeString(object body)
        {
            if (body == null)
            {
                throw new BadRequestException(StatusMessages.InvalidRequest);
            }

            string json;
            if (body is JsonElement element)
            {
                if (element.ValueKind == JsonValueKind.String)
                {
                    return element.GetString();
                }

                json = element.GetRawText();
            }
            else
            {
                json = body.ToString();
            }

            try
            {
                return JsonConvert.DeserializeObject<string>(json);
            }
            catch (Newtonsoft.Json.JsonException)
            {
                throw new BadRequestException(StatusMessages.InvalidRequest);
            }
        }
    }
}
