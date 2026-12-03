using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Newtonsoft.Json;
using ShoppingListServer.Exceptions;
using ShoppingListServer.Helpers;
using ShoppingListServer.Models;
using ShoppingListServer.Services.Interfaces;

namespace ShoppingListServer.Services
{
    public class AuthenticationService : IAuthenticationService
    {
        private readonly AppSettings _appSettings;
        IRestService _restService;

        public AuthenticationService(IOptions<AppSettings> appSettings, IRestService restService)
        {
            _appSettings = appSettings.Value;
            _restService = restService;
        }

        class FacebookAuthenticationResponse
        {
            [JsonProperty(PropertyName = "id")]
            public string Id { get; set; }

            [JsonProperty(PropertyName = "email")]
            public string EMail { get; set; }
        }

        public async Task<HttpResponseMessage> AuthenticateFacebook(FacebookProfile facebookProfile, string accessToken)
        {
            if (facebookProfile == null || string.IsNullOrWhiteSpace(accessToken))
            {
                throw new AccountAuthenticationFailedException();
            }

            // verify access token whith this link:
            // https://graph.facebook.com/debug_token?input_token=REPLACE_WITH_USER_ACCESS_TOKEN&access_token=REPLACE_WITH_FACEBOOK_APP_TOKEN
            // https://graph.facebook.com/debug_token?input_token=<user-token>&access_token=REPLACE_WITH_FACEBOOK_APP_TOKEN
            // verify that user exists
            // https://graph.facebook.com/me?access_token=REPLACE_WITH_USER_ACCESS_TOKEN

            // access_token=REPLACE_WITH_FACEBOOK_APP_ID
            // graph.facebook.com/debug_token?input_token={token-to-inspect}&access_token={app-token-or-admin-token}
            // https://graph.facebook.com/REPLACE_WITH_FACEBOOK_APP_ID?access_token=REPLACE_WITH_FACEBOOK_APP_TOKEN

        
            string uriString = "https://graph.facebook.com/me?fields=id,email&access_token="
                + Uri.EscapeDataString(accessToken);
            HttpResponseMessage response = await _restService.CreateGetRequest(uriString);
            if (response.IsSuccessStatusCode)
            {
                string content = await response.Content.ReadAsStringAsync();
                FacebookAuthenticationResponse fbResponse = JsonConvert.DeserializeObject<FacebookAuthenticationResponse>(content);
                if (fbResponse == null
                    || string.IsNullOrWhiteSpace(fbResponse.Id)
                    || !string.Equals(fbResponse.Id, facebookProfile.Id, StringComparison.Ordinal)
                    || string.IsNullOrEmpty(fbResponse.EMail)
                    || !string.Equals(fbResponse.EMail, facebookProfile.Email, StringComparison.OrdinalIgnoreCase))
                {
                    throw new AccountAuthenticationFailedException();
                }
            }
            return response;
        }

        public async Task<HttpResponseMessage> AuthenticateFacebookWithException(FacebookProfile facebookProfile, string accessToken)
        {
            HttpResponseMessage response = await AuthenticateFacebook(facebookProfile, accessToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new AccountAuthenticationFailedException();
            }
            return response;
        }

        class GoogleAuthenticationResponse
        {
            [JsonProperty(PropertyName = "user_id")]
            public string UserId { get; set; }

            [JsonProperty(PropertyName = "email")]
            public string EMail { get; set; }

            [JsonProperty(PropertyName = "verified_email")]
            public bool VerifiedEMail { get; set; }
        }

        public async Task<HttpResponseMessage> AuthenticateGoogle(GoogleUser googleUser, string accessToken)
        {
            if (googleUser == null || string.IsNullOrWhiteSpace(accessToken))
            {
                throw new AccountAuthenticationFailedException();
            }

            // verify access token whith this link:
            // https://www.googleapis.com/oauth2/v1/tokeninfo?access_token=

            string uriString = "https://www.googleapis.com/oauth2/v1/tokeninfo?access_token=" + Uri.EscapeDataString(accessToken);
            HttpResponseMessage response = await _restService.CreateGetRequest(uriString);

            if (response.IsSuccessStatusCode)
            {
                string content = await response.Content.ReadAsStringAsync();
                GoogleAuthenticationResponse googleResponse = JsonConvert.DeserializeObject<GoogleAuthenticationResponse>(content);
                if (googleResponse == null
                    || !googleResponse.VerifiedEMail
                    || string.IsNullOrEmpty(googleResponse.EMail)
                    || !string.Equals(googleResponse.EMail, googleUser.Email, StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrEmpty(googleUser.Id)
                        && !string.Equals(googleResponse.UserId, googleUser.Id, StringComparison.Ordinal)))
                {
                    throw new AccountAuthenticationFailedException();
                }
            }

            return response;
        }

        public async Task<HttpResponseMessage> AuthenticateGoogleWithException(GoogleUser googleUser, string accessToken)
        {
            HttpResponseMessage response = await AuthenticateGoogle(googleUser, accessToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new AccountAuthenticationFailedException();
            }
            return response;
        }

        class AppleAuthenticationToken
        {
            [JsonProperty(PropertyName = "access_token")]
            public string AccessToken { get; set; }

            [JsonProperty(PropertyName = "token_type")]
            public string TokenTypen { get; set; }

            [JsonProperty(PropertyName = "expires_in")]
            public int ExpiresIn { get; set; }

            [JsonProperty(PropertyName = "refresh_token")]
            public string RefreshToken { get; set; }

            [JsonProperty(PropertyName = "id_token")]
            public string IdToken { get; set; }
        }

        public async Task<HttpResponseMessage> AuthenticateApple(AppleAccount appleAccount)
        {
            if (appleAccount == null
                || string.IsNullOrWhiteSpace(appleAccount.AuthorizationCode)
                || string.IsNullOrWhiteSpace(appleAccount.UserId))
            {
                throw new AccountAuthenticationFailedException();
            }

            // https://developer.apple.com/documentation/sign_in_with_apple/generate_and_validate_tokens
            // POST https://appleid.apple.com/auth/token
            // client_id=GenericListApp.iOS.app
            // client_secret=
            // grant_type=refresh_token
            // refresh_token=appleAccount.Token
            string p8FileContents;
            try
            {
                p8FileContents = await System.IO.File.ReadAllTextAsync(_appSettings.AppleSignInP8SecretPath);
            }
            catch (Exception)
            {
                // A missing/unreadable key is a server configuration problem, but
                // the caller must not receive a path or stack trace.
                throw new AccountAuthenticationFailedException();
            }

            if (string.IsNullOrWhiteSpace(p8FileContents))
            {
                throw new AccountAuthenticationFailedException();
            }

            HttpResponseMessage response;
            string secret;
            try
            {
                secret = GenerateClientSecretJWT(p8FileContents);
            }
            catch (Exception)
            {
                throw new AccountAuthenticationFailedException();
            }

            using (FormUrlEncodedContent content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                { "grant_type", "authorization_code" },
                { "code", appleAccount.AuthorizationCode },
                { "client_id", _appSettings.AppleClientID ?? string.Empty },
                { "client_secret", secret },
            }))
            {
                HttpClient client = _restService.GetClient();
                if (!client.DefaultRequestHeaders.UserAgent.Any())
                {
                    var header = new ProductHeaderValue("Xamarin", "1.0");
                    client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue(header));
                }

                response = await client.PostAsync("https://appleid.apple.com/auth/token", content);
            }

            string authenticatedEMail = string.Empty;
            bool emailVerified = false;
            string sub = string.Empty;

            if (response.IsSuccessStatusCode)
            {
                try
                {
                    string responseContent = await response.Content.ReadAsStringAsync();
                    AppleAuthenticationToken authenticationToken =
                        JsonConvert.DeserializeObject<AppleAuthenticationToken>(responseContent);
                    if (authenticationToken == null || string.IsNullOrWhiteSpace(authenticationToken.IdToken))
                    {
                        throw new AccountAuthenticationFailedException();
                    }

                    JwtSecurityTokenHandler handler = new JwtSecurityTokenHandler();
                    if (!(handler.ReadToken(authenticationToken.IdToken) is JwtSecurityToken tokenS))
                    {
                        throw new AccountAuthenticationFailedException();
                    }

                    // Validate the claims that do not need Apple's signing keys.
                    // The token was received directly from Apple over TLS.
                    if (!string.Equals(tokenS.Issuer, "https://appleid.apple.com", StringComparison.Ordinal)
                        || tokenS.Audiences == null
                        || !tokenS.Audiences.Contains(_appSettings.AppleClientID)
                        || tokenS.ValidTo <= DateTime.UtcNow)
                    {
                        throw new AccountAuthenticationFailedException();
                    }

                    authenticatedEMail = tokenS.Claims.FirstOrDefault(claim => claim.Type == "email")?.Value ?? string.Empty;
                    emailVerified = string.Equals(
                        tokenS.Claims.FirstOrDefault(claim => claim.Type == "email_verified")?.Value,
                        "true",
                        StringComparison.OrdinalIgnoreCase);
                    sub = tokenS.Claims.FirstOrDefault(claim => claim.Type == "sub")?.Value ?? string.Empty;
                }
                catch (AccountAuthenticationFailedException)
                {
                    throw;
                }
                catch (Exception)
                {
                    throw new AccountAuthenticationFailedException();
                }
            }

            bool userIdValidation = !string.IsNullOrEmpty(sub)
                && string.Equals(sub, appleAccount.UserId, StringComparison.Ordinal);
            bool emailValidation = string.IsNullOrEmpty(authenticatedEMail)
                || (emailVerified && string.Equals(authenticatedEMail, appleAccount.Email, StringComparison.OrdinalIgnoreCase));

            if (!userIdValidation || !emailValidation)
            {
                throw new AccountAuthenticationFailedException();
            }

            return response;
        }

        public async Task<HttpResponseMessage> AuthenticateAppleWithException(AppleAccount appleAccount)
        {
            HttpResponseMessage response = await AuthenticateApple(appleAccount);
            if (!response.IsSuccessStatusCode)
            {
                throw new AccountAuthenticationFailedException();
            }
            return response;
        }

        public string GenerateClientSecretJWT(string p8FileContents)
        {
            var now = new DateTimeOffset(DateTime.UtcNow);

            string keyId = _appSettings.AppleSignInKeyId;
            string teamId = _appSettings.AppleTeamId;
            string serverId = _appSettings.AppleClientID;

            var headers = new Dictionary<string, object>
                {
                    {  "alg", "ES256" },
                    {  "kid", keyId }
                };

            var payload = new Dictionary<string, object>
                {
                    { "iss", teamId },
                    { "iat", now.ToUnixTimeSeconds() },
                    { "exp", now.AddHours(1).ToUnixTimeSeconds() },
                    { "aud", "https://appleid.apple.com"},
                    { "sub", serverId }
                };

            //var secretKeyLines = p8FileContents.Split('\n').ToList();
            //var secretKey = string.Concat(secretKeyLines.Where(l =>
            //                    !l.StartsWith("--", StringComparison.OrdinalIgnoreCase)
            //                    && !l.EndsWith("--", StringComparison.OrdinalIgnoreCase)));

            var p8privateKey = CleanP8Key(p8FileContents);

            // Get our headers/payloads into a json string
            var headerStr = "{" + string.Join(",", headers.Select(kvp => $"\"{kvp.Key}\":\"{kvp.Value.ToString()}\"")) + "}";
            var payloadStr = "{";
            foreach (var kvp in payload)
            {
                if (kvp.Value is int || kvp.Value is long || kvp.Value is double)
                    payloadStr += $"\"{kvp.Key}\":{kvp.Value.ToString()},";
                else
                    payloadStr += $"\"{kvp.Key}\":\"{kvp.Value.ToString()}\",";
            }
            payloadStr = payloadStr.TrimEnd(',') + "}";


            // Load the key text
            //var key = CngKey.Import(Convert.FromBase64String(secretKey), CngKeyBlobFormat.Pkcs8PrivateBlob);

            //using (var dsa = new ECDsaCng(key))
            //{
            //    var unsignedJwt = Base64UrlEncode(Encoding.UTF8.GetBytes(headerStr))
            //                            + "." + Base64UrlEncode(Encoding.UTF8.GetBytes(payloadStr));

            //    var signature = dsa.SignData(Encoding.UTF8.GetBytes(unsignedJwt), HashAlgorithmName.SHA256);

            //    return unsignedJwt + "." + Base64UrlEncode(signature);
            //}

            using (ECDsa key = ECDsa.Create())
            {
                key.ImportPkcs8PrivateKey(Convert.FromBase64String(p8privateKey), out _);

                var unsignedJwt = Base64UrlEncode(Encoding.UTF8.GetBytes(headerStr))
                    + "." + Base64UrlEncode(Encoding.UTF8.GetBytes(payloadStr));
                //byte[] encodedRequest = Encoding.UTF8.GetBytes(unsignedJwt);
                var signature = key.SignData(Encoding.UTF8.GetBytes(unsignedJwt), HashAlgorithmName.SHA256);
                //string signature = Base64UrlEncode(key.SignData(encodedRequest, HashAlgorithmName.SHA256));

                return $"{unsignedJwt}.{Base64UrlEncode(signature)}";
            }

        }

        static string CleanP8Key(string p8Contents)
        {
            // Remove whitespace
            var tmp = Regex.Replace(p8Contents, "\\s+", string.Empty, RegexOptions.Singleline);

            // Remove `---- BEGIN PRIVATE KEY ----` bits
            tmp = Regex.Replace(tmp, "-{1,}.*?-{1,}", string.Empty, RegexOptions.Singleline);

            return tmp;
        }

        static string Base64UrlEncode(byte[] data)
        {
            var base64 = Convert.ToBase64String(data, 0, data.Length);
            var base64Url = new StringBuilder();

            foreach (var c in base64)
            {
                if (c == '+')
                    base64Url.Append('-');
                else if (c == '/')
                    base64Url.Append('_');
                else if (c == '=')
                    break;
                else
                    base64Url.Append(c);
            }

            return base64Url.ToString();
        }
    }
}
