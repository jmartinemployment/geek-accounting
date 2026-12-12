//-----------------------------------------------------------------------
// <copyright file="Tax.cs" company="AccountGo">
// Copyright (c) 2015-2026 Marvin Perez and AccountGo contributors.
// SPDX-License-Identifier: AGPL-3.0-only
// <author>Marvin Perez</author>
// <date>1/11/2015 9:48:38 AM</date>
// </copyright>
//-----------------------------------------------------------------------

using Core.Domain.Financials;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Core.Domain.TaxSystem
{
    [Table("Tax")]
    [PublicIdPrefix("tax")]
    public partial class Tax : BaseEntity, ICompanyOwned, IHasPublicId
    {
        public string PublicId { get; set; } = string.Empty;
        public Tax()
        {
            TaxGroupTaxes = new HashSet<TaxGroupTax>();
            ItemTaxGroupTaxes = new HashSet<ItemTaxGroupTax>();
        }

        public int CompanyId { get; set; }

        public int? SalesAccountId { get; set; }
        public int? PurchasingAccountId { get; set; }
        [Required]
        [StringLength(50)]
        public string TaxName { get; set; } = null!;
        [Required]
        [StringLength(16)]
        public string TaxCode { get; set; } = null!;
        public decimal Rate { get; set; }
        public bool IsActive { get; set; }
        /// <summary>The first date this tax applies to (a rate change starts a new tax on a chosen date). Null: from the start.</summary>
        public System.DateTime? EffectiveFrom { get; set; }
        /// <summary>
        /// From this date new lines take <see cref="ReplacedByTaxId"/> instead. Lines already saved keep this tax and its rate.
        /// Null while the tax is current.
        /// </summary>
        public System.DateTime? RetiredFrom { get; set; }
        public int? ReplacedByTaxId { get; set; }
        public virtual Account? SalesAccount { get; set; }
        public virtual Account? PurchasingAccount { get; set; }

        public virtual ICollection<TaxGroupTax> TaxGroupTaxes { get; set; } = null!;
        public virtual ICollection<ItemTaxGroupTax> ItemTaxGroupTaxes { get; set; } = null!;
    }
}
