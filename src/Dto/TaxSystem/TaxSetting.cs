using System;
using Dto.Common;
namespace Dto.TaxSystem
{
    public class TaxSettingWrite
    {
        public string? TaxName { get; set; }
        public string? TaxCode { get; set; }
        public decimal Rate { get; set; }
        public bool IsActive { get; set; } = true;
        [PublicId("acct")]
        public int? SalesAccountId { get; set; }
        [PublicId("acct")]
        public int? PurchaseAccountId { get; set; }
    }

    public class TaxSetting
    {
        [PublicId("tax")]
        public int Id { get; set; }
        public string? TaxCode { get; set; }
        public string? TaxName { get; set; }
        public decimal Rate { get; set; }
        public bool IsActive { get; set; }
        public bool IsSystem { get; set; }
        [PublicId("acct")]
        public int? SalesAccountId { get; set; }
        public string? SalesAccountCode { get; set; }
        public string? SalesAccountName { get; set; }
        [PublicId("acct")]
        public int? PurchaseAccountId { get; set; }
        public string? PurchaseAccountCode { get; set; }
        public string? PurchaseAccountName { get; set; }
        public bool InUse { get; set; }
        public DateTime? EffectiveFrom { get; set; }
        public DateTime? RetiredFrom { get; set; }
        [PublicId("tax")]
        public int? ReplacedByTaxId { get; set; }
    }

    /// <summary>A new rate from a date: a new tax that takes over the name and code; the old one stays on the lines that have it.</summary>
    public class TaxRateChangeWrite
    {
        public decimal Rate { get; set; }
        public DateTime EffectiveFrom { get; set; }
    }
}
