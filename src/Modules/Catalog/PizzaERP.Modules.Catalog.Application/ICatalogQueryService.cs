namespace PizzaERP.Modules.Catalog.Application;

public interface ICatalogQueryService
{
    Task<IReadOnlyList<CatalogProduct>> GetProductsAsync(bool activeOnly, CancellationToken cancellationToken);
}
