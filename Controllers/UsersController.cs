using System;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.RateLimiting;
using ShoppingListServer.Entities;
using Newtonsoft.Json;
using ShoppingListServer.Models;
using ShoppingListServer.Helpers;
using ShoppingListServer.Models.Commands;
using ShoppingListServer.Services.Interfaces;
using System.Threading.Tasks;
using System.Security.Claims;
using System.Collections.Generic;
using ShoppingListServer.Logic;
using Microsoft.AspNetCore.Http;
using ShoppingListServer.Models.Requests;
using ShoppingListServer.Models.Responses;


namespace ShoppingListServer.Controllers
{
    [Authorize]
    [ApiController]
    [Route("[controller]")]
    public class UsersController : ControllerBase
    {
        protected IUserService _userService;
        protected IShoppingService _shoppingService;
        protected IEMailVerificationService _emailVerificationService;
        protected IAuthenticationService _authenticationService;

        public UsersController(
            IUserService userService,
            IShoppingService shoppingService,
            IEMailVerificationService emailVerificationService,
            IAuthenticationService authenticationService)
        {
            _userService = userService;
            _shoppingService = shoppingService;
            _emailVerificationService = emailVerificationService;
            _authenticationService = authenticationService;
        }

        // Is used to check if the server is reachable.
        [AllowAnonymous]
        [HttpHead("test")]
        public ActionResult TestMe()
        {
            return Ok();
        }

        [AllowAnonymous]
        [EnableRateLimiting("auth")]
        [HttpPost("authenticate")]
        public IActionResult Authenticate([FromBody]Authenticate model)
        {
            if (model == null || (string.IsNullOrWhiteSpace(model.Id) && string.IsNullOrWhiteSpace(model.Email)))
                return BadRequest(new { message = "Id or password is incorrect" });

            Result user = _userService.Authenticate(model.Id, model.Email, model.Password);

            if (user.WasFound == false)
                return BadRequest(new { message = "Id or password is incorrect" });

            return Ok(user.ReturnValue);
        }

        // Used to register users with id only or full users
        [AllowAnonymous]
        [EnableRateLimiting("auth")]
        [HttpPost("register")]
        public async Task<IActionResult> Register([FromBody] object user_json_object)
        {
            RegisterRequest registerRequest = RequestJson.Deserialize<RegisterRequest>(user_json_object);
            if (string.IsNullOrWhiteSpace(registerRequest.EMail)
                || string.IsNullOrWhiteSpace(registerRequest.Password))
            {
                return BadRequest(new { message = StatusMessages.InvalidRequest });
            }

            User new_user = new User
            {
                EMail = registerRequest.EMail,
                FirstName = registerRequest.FirstName,
                LastName = registerRequest.LastName,
                Username = registerRequest.Username
            };

            bool success = _userService.AddUser(new_user, registerRequest.Password);
            if (success)
            {
                await _emailVerificationService.SendEMailVerificationCodeAndAddToken(new_user.Id);
                return Ok(new_user.ToUserResponse());
            }
            else
            {
                return BadRequest(new { message = "Not registered" });
            };

        }

        [AllowAnonymous]
        [EnableRateLimiting("auth")]
        [HttpPost("register_apple")]
        public async Task<IActionResult> RegisterApple([FromBody] object json)
        {
            Tuple<AppleAccount, string> tuple = RequestJson.Deserialize<Tuple<AppleAccount, string>>(json);
            if (tuple?.Item1 == null || string.IsNullOrWhiteSpace(tuple.Item2))
                return BadRequest(new { message = StatusMessages.InvalidRequest });

            AppleAccount appleAccount = tuple.Item1;
            string password = tuple.Item2;
            User user = await _userService.RegisterAppleUser(appleAccount, password);
            if (user != null)
            {
                return Ok(user.ToUserResponse());
            }
            return BadRequest(new { message = StatusMessages.SomethingWentWrong });
        }

        [AllowAnonymous]
        [EnableRateLimiting("auth")]
        [HttpPost("register_google")]
        public async Task<IActionResult> RegisterGoogle([FromBody] object json)
        {
            Tuple<GoogleUser, string, string> tuple = RequestJson.Deserialize<Tuple<GoogleUser, string, string>>(json);
            if (tuple?.Item1 == null
                || string.IsNullOrWhiteSpace(tuple.Item2)
                || string.IsNullOrWhiteSpace(tuple.Item3))
            {
                return BadRequest(new { message = StatusMessages.InvalidRequest });
            }

            GoogleUser googleUser = tuple.Item1;
            string accessToken = tuple.Item2;
            string password = tuple.Item3;

            User user = await _userService.RegisterGoogleUser(googleUser, accessToken, password);
            if (user != null)
            {
                return Ok(user.ToUserResponse());
            }
            return BadRequest(new { message = StatusMessages.SomethingWentWrong });
        }

        [AllowAnonymous]
        [EnableRateLimiting("auth")]
        [HttpPost("register_facebook")]
        public async Task<IActionResult> RegisterFacebook([FromBody] object json)
        {
            Tuple<FacebookProfile, string, string> tuple = RequestJson.Deserialize<Tuple<FacebookProfile, string, string>>(json);
            if (tuple?.Item1 == null
                || string.IsNullOrWhiteSpace(tuple.Item2)
                || string.IsNullOrWhiteSpace(tuple.Item3))
            {
                return BadRequest(new { message = StatusMessages.InvalidRequest });
            }

            FacebookProfile facebookProfile = tuple.Item1;
            string accessToken = tuple.Item2;
            string password = tuple.Item3;
            // verify access token whith this link:
            // https://graph.facebook.com/debug_token?input_token=REPLACE_WITH_USER_ACCESS_TOKEN&access_token=REPLACE_WITH_FACEBOOK_APP_TOKEN
            // https://graph.facebook.com/debug_token?input_token=<user-token>&access_token=REPLACE_WITH_FACEBOOK_APP_TOKEN
            // verify that user exists
            // https://graph.facebook.com/me?access_token=REPLACE_WITH_USER_ACCESS_TOKEN

            // access_token=REPLACE_WITH_FACEBOOK_APP_ID
            // graph.facebook.com/debug_token?input_token={token-to-inspect}&access_token={app-token-or-admin-token}
            // https://graph.facebook.com/REPLACE_WITH_FACEBOOK_APP_ID?access_token=REPLACE_WITH_FACEBOOK_APP_TOKEN

            User user = await _userService.RegisterFacebookUser(facebookProfile, accessToken, password);
            if (user != null)
            {
                return Ok(user.ToUserResponse());
            }
            return BadRequest(new { message = StatusMessages.SomethingWentWrong });
        }

        /*
        [Authorize(Roles = Role.User)]
        [HttpGet("all")]
        public IActionResult GetAll()
        {
            var users =  _userService.GetAll();
            return Ok(users);
        }
        */

        // Updates a user given a User serialized json object. Only fields
        // that are not null are updated. It't possible to update the following
        // properties with this method:
        // - FirstName
        // - LastName
        // - UserName
        // - EMail
        // - Color
        //
        // Update the password with a PATCH request to /users/password.
        [HttpPatch("user")]
        public IActionResult UpdateUser([FromBody] object jsonBody)
        {
            User userUpdate = RequestJson.Deserialize<User>(jsonBody);
            string currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            bool success = _userService.UpdateUser(currentUserId, userUpdate);
            if (success)
                return Ok();
            else
                return BadRequest(StatusMessages.SomethingWentWrong);
        }

        /// <summary>
        /// Delets the logged in users account.
        /// Removes all contacts of the user and other user that have this user as contact.
        /// Removes all list permissions. Does not remove lists for everyone for those lists where this user has delete permissions on.
        /// </summary>
        /// <returns></returns>
        [HttpDelete("user")]
        public async Task<IActionResult> RemoveUser()
        {
            string currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);

            // Delete all lists or permissions of the user to the list.
            await _shoppingService.DeleteAllListsOfUser(currentUserId, false);
            // Remove the user from the database.
            bool success = await _userService.RemoveUser(currentUserId);
            if (success)
                return Ok();
            else
                return BadRequest(StatusMessages.SomethingWentWrong);
        }

        // Update the currently logged ins password. The password will not
        // be stored in clear text but instead in a hashed form using a
        // secure SHA​-512 hashing operation with a random salt.
        // Warning: Currently, it is possible to change the password without providing the current password.
        //          This would allow someone else that has access to the device to change the password without the owner noticing.
        // \jsonBody - serialized json string object that is the password in clear text.
        [HttpPatch("password")]
        public IActionResult UpdatePassword([FromBody] object jsonBody)
        {
            string passwordUpdate = RequestJson.DeserializeString(jsonBody);
            if (string.IsNullOrWhiteSpace(passwordUpdate))
                return BadRequest(new { message = StatusMessages.PasswordInvalid });

            string currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            bool success = _userService.UpdateUserPassword(currentUserId, passwordUpdate);
            if (success)
                return Ok();
            else
                return BadRequest(StatusMessages.SomethingWentWrong);
        }

        /// <summary>
        /// This is the fallback when the link in the reset password e-mail is clicked
        /// although the app isn't installed. This link should only be used as app-link.
        /// see <see cref="IResetPasswordService.SendResetPasswordEMailAndAddToken(string)"/>
        /// </summary>
        /// <returns></returns>
        [HttpGet("rp/{code}")]
        [AllowAnonymous]
        public IActionResult HandleAppLinkResetPassword(string code)
        {
            string redirectToMainPage = HtmlPageFactory.CreateRedirectToShoppingNowPage();
            return base.Content(redirectToMainPage, "text/html");
        }

        [HttpGet("{id}")]
        public IActionResult GetById(string id)
        {
            // only allow admin to access other user records
            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);

            if (id != currentUserId && !User.IsInRole(Role.Admin))
                return Forbid();

            var user = _userService.GetById(id);

            if (user == null)
                return NotFound();

            return Ok(user.ToUserResponse());
        }

        // Redirects the user to the main page.
        //
        // This link should be catched by the ShoppingNow app before this post request is even sent.
        // The app will then send a /contact/{userId} post instead which will be processed in AddContact().
        // If ShoppingNow isn't installed, the user is instead redirected to the main page where
        // they can find a link to install the app.
        [HttpPost("contactlink/{userId}")]
        [AllowAnonymous]
        public IActionResult AddContactViaLink(string userId)
        {
            string redirectToMainPage = HtmlPageFactory.CreateRedirectToShoppingNowPage();
            return base.Content(redirectToMainPage, "text/html");
        }

        [HttpPost("contact")]
        public async Task<IActionResult> AddContact([FromBody] object jsonBody)
        {
            UserContactDTO contact = RequestJson.Deserialize<UserContactDTO>(jsonBody);
            if (contact?.User == null
                || !Enum.IsDefined(typeof(UserContactType), contact.Type)
                || (string.IsNullOrWhiteSpace(contact.User.Id) && string.IsNullOrWhiteSpace(contact.User.EMail)))
            {
                return BadRequest(new { message = StatusMessages.InvalidRequest });
            }

            await _userService.AddOrUpdateContact(User.FindFirstValue(ClaimTypes.NameIdentifier), contact.User, contact.Type, false);
            return Ok();
        }

        [HttpPatch("contact")]
        public async Task<IActionResult> UpdateContact([FromBody] object jsonBody)
        {
            UserContactDTO contact = RequestJson.Deserialize<UserContactDTO>(jsonBody);
            if (contact?.User == null
                || !Enum.IsDefined(typeof(UserContactType), contact.Type)
                || (string.IsNullOrWhiteSpace(contact.User.Id) && string.IsNullOrWhiteSpace(contact.User.EMail)))
            {
                return BadRequest(new { message = StatusMessages.InvalidRequest });
            }

            await _userService.AddOrUpdateContact(User.FindFirstValue(ClaimTypes.NameIdentifier), contact.User, contact.Type, true);
            return Ok();
        }

        [HttpDelete("contact/{userId}")]
        public IActionResult RemoveContact(string userId)
        {
            bool success = _userService.RemoveContact(User.FindFirstValue(ClaimTypes.NameIdentifier), new User() { Id = userId });
            if (success)
                return Ok();
            else
                return BadRequest(StatusMessages.ContactNotFound);
        }

        [HttpGet("contacts")]
        public IActionResult GetContacts()
        {
            List<UserContact> contacts = _userService.GetContacts(User.FindFirstValue(ClaimTypes.NameIdentifier));
            List<UserContactResponseDto> contactsReturn = new List<UserContactResponseDto>();
            foreach (UserContact contact in contacts)
            {
                contactsReturn.Add(new UserContactResponseDto(contact.UserTarget.ToUserResponse(), contact.UserContactType));
            }
            if (contactsReturn != null)
                return Ok(contactsReturn);
            else
                return BadRequest(StatusMessages.SomethingWentWrong);
        }

        /// <summary>
        /// Generates a token of the new user share id. The user share id can be used by someone
        /// else to add themselfs to the users contact list and vice versa,
        /// see <see cref="AddUserFromContactShareId(string, string)"/>
        /// Writes it in <see cref="User.ContactShareId"/>
        /// The token expires after two days.
        /// </summary>
        /// <param name="currentUserId">Id of the currently logged in user</param>
        /// <returns>The share id.</returns>
        [HttpPost("generate_share_id")]
        public IActionResult GenerateOrExtendContactShareId()
        {
            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            string contactShareId = _userService.GenerateOrExtendContactShareId(currentUserId);
            // Bare token, text/plain: a JSON-quoted string breaks every client's share link.
            return Content(contactShareId, "text/plain");
        }

        /// <summary>
        /// Add the currently logged in user to contacts of the user that created the given contactSharedId.
        /// (with <see cref="GenerateOrExtendContactShareId(string)"/>)
        /// 
        /// Possible status messages:
        /// <see cref="StatusMessages.CannotAddYourselfAsContact"/> if the link was created by the logged in user.
        /// <see cref="StatusMessages.ContactLinkExpired"/> if the link has been expired (older than 2 days).
        /// <see cref="StatusMessages.UserNotFound"/> if the user that created the link doesn't exist.
        /// </summary>
        /// <param name="currentUserId"></param>
        /// <param name="contactShareId"><see cref="User.ContactShareId"/> created by another user.</param>
        [HttpPost("contact_share_id")]
        public async Task<IActionResult> AddContactByShareId([FromBody] object jsonBody)
        {
            Tuple<string> contactShareId = RequestJson.Deserialize<Tuple<string>>(jsonBody);
            if (string.IsNullOrWhiteSpace(contactShareId.Item1))
                return BadRequest(new { message = StatusMessages.InvalidRequest });

            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            User targetUser = await _userService.AddUserFromContactShareId(currentUserId, contactShareId.Item1);
            return Ok(targetUser.ToUserResponse());
        }

        [HttpGet("contact_share_id/{contactShareId}")]
        public IActionResult GetUserByShareId(string contactShareId)
        {
            User targetUser = _userService.GetUserFromContactShareId(contactShareId);
            return Ok(targetUser.ToUserResponse());
        }

        /// <summary>
        /// This is the fallback when adding a new contact via app-link.
        /// The link is generated on client side.
        /// </summary>
        /// <returns></returns>
        [HttpGet("csid/{contactId}")]
        [AllowAnonymous]
        public IActionResult HandleAppLinkAddContact(string contactId)
        {
            string redirectToMainPage = HtmlPageFactory.CreateRedirectToShoppingNowPage();
            return base.Content(redirectToMainPage, "text/html");
        }

        /// <summary>
        /// Assigns the given FcmToken to the given user. Every user can only have one FcmToken assigned
        /// meaning that only one device can receive push notifications per user.
        /// FcmTokens are used to send push notifications
        /// (notifications that reach the client if the app is in background or closed)
        /// to users via Firebase Cloud Messaging.
        /// If a user has no token assigned, they are unable to receive push notifications.
        /// </summary>
        /// <param name="jsonBody">Tuple<string> containing the FcmToken</param>
        /// <exception cref="UserNotFoundException">If the user could not be found.</exception>
        [HttpPost("register_fcm_token")]
        public IActionResult RegisterFcmToken([FromBody] object jsonBody)
        {
            Tuple<string> fcmToken = RequestJson.Deserialize<Tuple<string>>(jsonBody);
            if (string.IsNullOrWhiteSpace(fcmToken.Item1))
                return BadRequest(new { message = StatusMessages.InvalidRequest });

            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            _userService.RegisterFcmToken(currentUserId, fcmToken.Item1);
            return Ok();
        }

        [HttpPost("unregister_fcm_token")]
        public IActionResult UnregisterFcmToken([FromBody] object jsonBody)
        {
            Tuple<string> fcmToken = RequestJson.Deserialize<Tuple<string>>(jsonBody);
            if (string.IsNullOrWhiteSpace(fcmToken.Item1))
                return BadRequest(new { message = StatusMessages.InvalidRequest });

            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            _userService.UnregisterFcmToken(currentUserId, fcmToken.Item1);
            return Ok();
        }

        /// <summary>
        /// Uploads or replaces the profile picture of the logged in user.
        /// </summary>
        /// <param name="form">The image file and the <c>ImageInfo</c> JSON.</param>
        /// <returns></returns>
        [Consumes("multipart/form-data")]
        [RequestFormLimits(MultipartBodyLengthLimit = 6 * 1024 * 1024)]
        [HttpPost("profile_picture")]
        public async Task<IActionResult> AddOrUpdateProfilePicture([FromForm] ShoppingListServer.Models.Commands.ProfilePictureUploadRequest request)
        {
            if (request?.File == null || request.File.Length == 0)
                return BadRequest(new { message = StatusMessages.ProfilePictureInvalid });

            ImageInfo info = null;
            if (!string.IsNullOrWhiteSpace(request.JsonString))
            {
                try
                {
                    info = JsonConvert.DeserializeObject<ImageInfo>(request.JsonString);
                }
                catch (JsonException)
                {
                    return BadRequest(new { message = StatusMessages.ProfilePictureInvalid });
                }
            }

            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            bool saved = await _userService.AddOrUpdateProfilePicture(currentUserId, request.File, info);
            if (!saved)
                return BadRequest(new { message = StatusMessages.ProfilePictureInvalid });

            return Ok();
        }

        /// <summary>
        /// To update only the transformation of the picture and not the image file itself.
        /// </summary>
        /// <param name="jsonBody">ImageTransformationDTO</param>
        /// <returns></returns>
        [HttpPost("profile_picture_transformation")]
        public IActionResult UpdateProfilePictureTransformation([FromBody] object jsonBody)
        {
            ImageTransformationDTO transformation = RequestJson.Deserialize<ImageTransformationDTO>(jsonBody);
            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            _userService.UpdateProfilePictureTransformation(currentUserId, transformation);
            return Ok();
        }

        [HttpDelete("profile_picture")]
        public async Task<IActionResult> RemoveProfilePicture()
        {
            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            await _userService.RemoveProfilePicture(currentUserId);
            return Ok();
        }

        /// <summary>
        /// Returns last change times of all the profile pictures of users that this user can be associated with.
        /// Associated users are those that are in the contacts list and that appear in shared lists.
        /// </summary>
        /// <returns>List<UserPictureLastChangeTimeDTO></returns>
        [Authorize(Roles = Role.User)]
        [HttpGet("profile_picture_lastchange")]
        public IActionResult GetProfilePictureLastChangeTimes()
        {
            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            List<UserPictureLastChangeTimeDTO> lastChangeTimes = _userService.GetUserPictureLastChangeTimes(currentUserId);
            if (lastChangeTimes != null)
            {
                return Ok(lastChangeTimes);
            }
            return BadRequest(new { message = "Not Found" });
        }

        /// <summary>
        /// Returns <see cref="User.ProfilePictureInfo"/> of the profile picture of the given user.
        /// </summary>
        /// <param name="userId"></param>
        /// <returns>ImageInfo</returns>
        [Authorize(Roles = Role.User + "," + Role.Admin)]
        [HttpGet("profile_picture_info/{userId}")]
        public IActionResult GetProfilePictureInfo(string userId)
        {
            if (_userService.GetById(userId) == null)
                return NotFound();

            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (!User.IsInRole(Role.Admin) && !_userService.IsAssociatedUser(currentUserId, userId))
                return Forbid();

            ImageInfo info = _userService.GetProfilePictureInfo(userId);
            if (info == null)
                return NotFound();

            return Ok(info);
        }

        /// <summary>
        /// Returns the profile picture bytes after checking the caller's association with the target user.
        /// </summary>
        /// <param name="userId">target user</param>
        /// <returns>The profile picture bytes</returns>
        [Authorize(Roles = Role.User + "," + Role.Admin)]
        [HttpGet("profile_picture/{userId}")]
        public IActionResult GetProfilePicture(string userId)
        {
            if (_userService.GetById(userId) == null)
                return NotFound();

            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (!User.IsInRole(Role.Admin) && !_userService.IsAssociatedUser(currentUserId, userId))
                return Forbid();

            var picture = _userService.GetProfilePictureData(userId);
            if (picture == null)
                return NotFound();

            Response.Headers.CacheControl = "no-store";
            Response.Headers["X-Content-Type-Options"] = "nosniff";
            return File(picture.Data, picture.ContentType);
        }

    }
}
