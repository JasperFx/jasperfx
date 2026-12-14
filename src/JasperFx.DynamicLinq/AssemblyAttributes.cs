using JasperFx.Linq;

// jasperfx#1417: how JasperFx.Linq.DynamicQuery finds this engine. It loads this assembly by name on first use and
// creates the engine named here, so an application only has to deploy the package.
[assembly: DynamicQueryEngine(typeof(DynamicLinqQueryEngine))]
