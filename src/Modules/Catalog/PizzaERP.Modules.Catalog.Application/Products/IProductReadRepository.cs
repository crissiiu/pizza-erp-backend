using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace PizzaERP.Modules.Catalog.Application.Products
{
    public interface IProductReadRepository
    {
        Task<OffsetPage<ProductListItem>> GetOffsetPageAsync(
            ProductOffsetQuery query,
            CancellationToken cancellationToken);

        Task<CursorPage<ProductListItem>> GetCursorPageAsync(
            ProductCursorQuery query,
            CancellationToken cancellationToken);
    }
}
