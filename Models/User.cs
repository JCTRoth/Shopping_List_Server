using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Drawing;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using ShoppingListServer.Models;
using ShoppingListServer.Models.ShoppingData;

namespace ShoppingListServer.Entities
{
    public class User
    {

        [Key, Required]
        public string Id { get; set; }

        public string EMail { get; set; }
        public string FirstName { get; set; }
        public string LastName { get; set; }
        [Unicode(true)]
        public string Username { get; set; }
        /// <summary>
        /// An Id that is set by some external source, like when using
        /// sign-in with apple, google, or facebook
        /// </summary>
        public string ExternalId { get; set; }
        // User Color.ToArgb() and Color.FromArgb(Color) to work with this.
        public System.Int32? ColorArgb { get; set; }
        // Method to access ColorArgb as a System.Drawing.Color
        [JsonIgnore, System.Text.Json.Serialization.JsonIgnore,NotMapped]
        public Color? Color
        {
            get => ColorArgb.HasValue ? System.Drawing.Color.FromArgb(ColorArgb.Value) : null;
            set => ColorArgb = value.HasValue ? value.Value.ToArgb() : null;
        }
        // Hashed Password
        public string PasswordHash { get; set; }
        // Salt: part of the hashing algorithm.
        [MaxLength(16)]
        public byte[] Salt { get; set; }

        [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
        // Allow only users to register via the API
        // Value send from request will be ignored -> Default value is applied
        public string Role { get; set; } = "user";

        public string Token { get; set; }

        /// <summary>
        /// Firebase Clout Messaging token. Is used to send notifications to clients.
        /// </summary>
        [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
        public virtual List<FcmToken> FcmTokens { get; set; } = new List<FcmToken>();

        public bool IsVerified { get; set; } = false;

        [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
        public virtual List<PasswordAccess> AlternativePasswords { get; set; } = new List<PasswordAccess>();

        /// <summary>
        /// Id that can be used to share this user with other users so that both are adding each other as contacs.
        /// </summary>
        public virtual ExpirationToken ContactShareId { get; set; }

        [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
        public virtual List<EMailVerificationToken> EMailVerificationTokens { get; set; } = new List<EMailVerificationToken>();

        [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
        public virtual List<ResetPasswordToken> ResetPasswordTokens { get; set; } = new List<ResetPasswordToken>();

        [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
        public virtual List<ShoppingListPermission> ShoppingListPermissions { get; set; } = new List<ShoppingListPermission>();

        // This users contacts. UserSourceId == this.Id
        [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
        public virtual List<UserContact> UserContactsThis { get; set; } = new List<UserContact>();

        // Other users that have this user as contact. UserTargetId == this.Id
        [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
        public virtual List<UserContact> UserContactsOthers { get; set; } = new List<UserContact>();

        /// <summary>
        /// Stores image transformation and dates when the image was last changed.
        /// </summary>
        [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
        public virtual ImageInfo ProfilePictureInfo { get; set; }

        [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
        public virtual ProfilePictureData ProfilePictureData { get; set; }

        // Does not copy EMailVerificationTokens.
        public User Copy()
        {
            byte[] saltCopy = null;
            if (Salt != null)
            {
                saltCopy = new byte[Salt.Length];
                System.Array.Copy(Salt, 0, saltCopy, 0, Salt.Length);
            }
            return new User
            {
                Id = Id == null ? null : new string(Id),
                EMail = EMail == null ? null : new string(EMail),
                FirstName = FirstName == null ? null : new string(FirstName),
                LastName = LastName == null ? null : new string(LastName),
                Username = Username == null ? null : new string(Username),
                ColorArgb = ColorArgb,
                PasswordHash = PasswordHash == null ? null : new string(PasswordHash),
                Salt = saltCopy,
                Role = Role == null ? null : new string(Role),
                Token = Token == null ? null : new string(Token),
                IsVerified = IsVerified,
                ShoppingListPermissions = new List<ShoppingListPermission>(ShoppingListPermissions)
            };
        }
    }
}