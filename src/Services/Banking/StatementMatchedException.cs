// Copyright (c) 2015-2026 Marvin Perez and AccountGo contributors.
// SPDX-License-Identifier: AGPL-3.0-only

#nullable enable
using System;
using System.Globalization;

namespace Services.Banking
{
    /// <summary>The entry is matched to a bank statement line, or ticked in a reconciliation: it must be unmatched first.</summary>
    public sealed class StatementMatchedException : InvalidOperationException
    {
        public const string ErrorCode = "STATEMENT_MATCHED";

        public StatementMatchedException(string bankName, DateTime date, bool inReconciliation)
            : base(inReconciliation
                ? $"This payment is ticked in the {bankName} reconciliation to {date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}. Untick it there first."
                : $"This payment is matched to a {bankName} statement line of {date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}. Unmatch it in Reconcile first.")
        {
        }
    }
}
