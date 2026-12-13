using BazaarHub.Data;
using System.ComponentModel.DataAnnotations;

namespace BazaarHub.Models
{
    public class Sale
    {
        [Key]
        public int Id { get; set; }

        [Required]
        public int ItemId { get; set; }
        public Item Item { get; set; } = null!;

        // Optional: set when a specific variant was sold at the counter.
        public int? VariantId { get; set; }
        public ProductVariant? Variant { get; set; }

        [MaxLength(300)]
        public string? VariantLabel { get; set; }

        [Range(1, ValidationLimits.MaxQuantityPerTransaction)]
        public int QuantitySold { get; set; }

        [Range(0, 1_000_000_000_000)]
        public decimal TotalPrice { get; set; }

        public DateTime SaleDate { get; set; }   // set by SaleService

        // Who made this sale (a Shopkeeper)
        [Required]
        public string ShopkeeperId { get; set; } = string.Empty;
        public ApplicationUser Shopkeeper { get; set; } = null!;

        // Which shop this sale happened at (denormalized for easy history queries)
        [Required]
        public int ShopId { get; set; }
        public Shop Shop { get; set; } = null!;
    }
}
