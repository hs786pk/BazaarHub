using BazaarHub.Data;
using BazaarHub.Models;

namespace BazaarHub.Services;

public enum PriceCheck { Valid, InvalidPrice, TotalOverflow }

/// <summary>Rules shared by orders and counter sales.</summary>
public static class CommerceRules
{
    // "Large / Red / Cotton"; falls back to the SKU when the variant has no options.
    public static string VariantLabel(ProductVariant v)
    {
        var label = string.Join(" / ", new[] { v.Size, v.Colour, v.Model, v.Material }
            .Where(p => !string.IsNullOrWhiteSpace(p)));
        return label.Length > 0 ? label : v.SKU;
    }

    // Checks the unit price and computes the line total without overflowing.
    public static PriceCheck ValidatePrice(decimal unitPrice, int quantity, out decimal total)
    {
        total = 0;

        if (unitPrice < 0 ||
            unitPrice > ValidationLimits.MaxPrice ||
            decimal.Round(unitPrice, 2) != unitPrice)
            return PriceCheck.InvalidPrice;

        try
        {
            total = checked(unitPrice * quantity);
            return PriceCheck.Valid;
        }
        catch (OverflowException)
        {
            return PriceCheck.TotalOverflow;
        }
    }
}
