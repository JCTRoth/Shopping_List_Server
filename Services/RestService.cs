using System;
using System.Net.Http;
using System.Threading.Tasks;
using ShoppingListServer.Services.Interfaces;

namespace ShoppingListServer.Services
{
    public class RestService : IRestService
    {
        // Reuse one client so repeated social sign-ins do not leak sockets.
        private static readonly HttpClient Client = new HttpClient
        {
            // Social sign-in providers should not be able to hold an API
            // request open for the default 100 seconds.
            Timeout = TimeSpan.FromSeconds(10)
        };

        public HttpClient GetClient()
        {
            return Client;
        }

        public async Task<HttpResponseMessage> CreateGetRequest(string uriString)
        {
            try
            {
                HttpResponseMessage response = await Client.GetAsync(new Uri(uriString));
                if (!response.IsSuccessStatusCode)
                {
                    response.ReasonPhrase = await response.Content.ReadAsStringAsync();
                }
                return response;
            }
            catch (Exception ex)
            {
                Console.WriteLine("CreateGetRequest {0}", ex.Message);
            }
            return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
        }

    }
}
