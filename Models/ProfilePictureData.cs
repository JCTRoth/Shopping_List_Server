using System.ComponentModel.DataAnnotations;

namespace ShoppingListServer.Models
{
    public class ProfilePictureData
    {
        [Key, Required]
        public string UserId { get; set; }

        [Required]
        public byte[] Data { get; set; }

        [Required]
        public string ContentType { get; set; }
    }
}
