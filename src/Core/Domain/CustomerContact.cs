using Core.Domain.Sales;
using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations.Schema;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Core.Domain
{
    [Table("CustomerContact")]
    public class CustomerContact : BaseEntity, ICompanyOwned
    {
        public int CompanyId { get; set; }
        public int ContactId { get; set; }
        public int CustomerId { get; set; }
        /// <summary>What the person does for this client ("Office manager"). The same person can hold a different role at another client.</summary>
        [System.ComponentModel.DataAnnotations.StringLength(100)]
        public string? Role { get; set; }

        public virtual Customer Customer { get; set; } = null!;

        public virtual Contact Contact { get; set; } = null!;
    }
}
