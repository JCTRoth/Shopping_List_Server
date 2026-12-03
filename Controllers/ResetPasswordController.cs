using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using ShoppingListServer.Helpers;
using ShoppingListServer.Models;
using ShoppingListServer.Services.Interfaces;


namespace ShoppingListServer.Controllers
{
    [Authorize]
    [ApiController]
    [Route("rp")]
    [EnableRateLimiting("auth")]
    public class ResetPasswordController : Controller
    {
        private IResetPasswordService _resetPasswordService;

        public ResetPasswordController(IResetPasswordService resetPasswordService)
        {
            _resetPasswordService = resetPasswordService;
        }

        /// <summary>
        /// First step of resetting the password is to request an email that contains the
        /// reset password code.
        /// </summary>
        /// <param name="jsonBody"></param>
        /// <returns></returns>
        [HttpPost("requestcode")]
        [AllowAnonymous]
        public async Task<IActionResult> RequestResetPasswordCode([FromBody] object jsonBody)
        {
            Tuple<string> email = RequestJson.Deserialize<Tuple<string>>(jsonBody);
            if (string.IsNullOrWhiteSpace(email.Item1))
                return BadRequest(new { message = StatusMessages.InvalidRequest });

            // Always answer the same way, whether the address exists or not.
            await _resetPasswordService.SendResetPasswordEMailAndAddToken(email.Item1);
            return Ok();
        }

        /// <summary>
        /// Second step of resetting the password is to check if the entered
        /// reset password code is valid. It should be the same as the one
        /// that was sent by mail with
        /// <see cref="RequestResetPasswordCode(object)"/>
        /// </summary>
        /// <param name="jsonBody"></param>
        /// <returns></returns>
        [HttpPost("codevalid")]
        [AllowAnonymous]
        public IActionResult IsResetPasswordCodeValid([FromBody] object jsonBody)
        {
            Tuple<string, string> tuple = RequestJson.Deserialize<Tuple<string, string>>(jsonBody);
            string email = tuple.Item1;
            string code = tuple.Item2;
            bool success = _resetPasswordService.CheckIfCodeExistsWithException(email, code);
            if (success)
                return Ok();
            else
                return BadRequest(StatusMessages.SomethingWentWrong);
        }

        /// <summary>
        /// Thirds step of resetting the password is to actually reset it using
        /// the code that was sent via email, see
        /// <see cref="RequestResetPasswordCode(object)"/>
        /// </summary>
        /// <param name="jsonBody"></param>
        /// <returns></returns>
        [HttpPost("resetpassword")]
        [AllowAnonymous]
        public IActionResult ResetPassword([FromBody] object jsonBody)
        {
            Tuple<string, string, string> tuple = RequestJson.Deserialize<Tuple<string, string, string>>(jsonBody);
            string email = tuple.Item1;
            string code = tuple.Item2;
            string newPassword = tuple.Item3;
            bool success = _resetPasswordService.SetPassword(email, code, newPassword);
            if (success)
                return Ok();
            else
                return BadRequest(StatusMessages.SomethingWentWrong);
        }
    }
}
