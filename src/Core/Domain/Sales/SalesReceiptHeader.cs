//-----------------------------------------------------------------------
// <copyright file="SalesReceiptHeader.cs" company="AccountGo">
// Copyright (c) 2015-2026 Marvin Perez and AccountGo contributors.
// SPDX-License-Identifier: AGPL-3.0-only
// <author>Marvin Perez</author>
// <date>1/11/2015 9:48:38 AM</date>
// </copyright>
//-----------------------------------------------------------------------

using Core.Domain.Financials;
using System;
using System.Linq;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations.Schema;

#nullable enable

namespace Core.Domain.Sales
{
    [Table("SalesReceiptHeader")]
    [PublicIdPrefix("rcpt")]
    public partial class SalesReceiptHeader : BaseEntity, ICompanyOwned, IHasPublicId
    {
        public string PublicId { get; set; } = string.Empty;
        public SalesReceiptHeader()
        {
            SalesReceiptLines = new HashSet<SalesReceiptLine>();
            CustomerAllocations = new HashSet<CustomerAllocation>();
        }

        public int CompanyId { get; set; }

        public int CustomerId { get; set; }
        public int? GeneralLedgerHeaderId { get; set; }
        public int? AccountToDebitId { get; set; }
        public string? No { get; set; }
        public DateTime Date { get; set; }
        public decimal Amount { get; set; }
        public int? Status { get; set; }
        public string? PaymentMethod { get; set; }
        public string? ReferenceNo { get; set; }
        public string? Memo { get; set; }

        /// <summary>
        /// A reversed receipt keeps its amount, lines and posting; the reversal posts a linked reversing entry on
        /// <see cref="ReversalDate"/> and a negative allocation for each allocation it had, so each invoice it paid reopens.
        /// </summary>
        public DateTime? ReversalDate { get; set; }
        public string? ReversalReason { get; set; }
        /// <summary>When the reversal was recorded (UTC).</summary>
        public DateTime? ReversedAt { get; set; }
        public int? ReversalGeneralLedgerHeaderId { get; set; }
        public virtual GeneralLedgerHeader? ReversalGeneralLedgerHeader { get; set; }

        [NotMapped]
        public bool IsReversed => ReversalDate.HasValue;

        public virtual Customer Customer { get; set; } = null!;
        public virtual GeneralLedgerHeader? GeneralLedgerHeader { get; set; }
        public virtual Account? AccountToDebit { get; set; }
        public virtual ICollection<SalesReceiptLine> SalesReceiptLines { get; set; } = null!;
        public virtual ICollection<CustomerAllocation> CustomerAllocations { get; set; } = null!;

        [NotMapped]
        public decimal AvailableAmountToAllocate { get { return GetAvailableAmountToAllocate(); } }
        private decimal GetAvailableAmountToAllocate()
        {
            // A reversed receipt has nothing left to apply: its money went back.
            if (IsReversed) return 0m;
            return SalesReceiptLines.Sum(a => a.AmountPaid) - CustomerAllocations.Sum(a => a.Amount);
        }
    }
}
