namespace Mkt.Sync.Tests;

/// <summary>
/// Os testes de escrita local correm um de cada vez. Eles dividem um banco com
/// poucas linhas, e ali o DELETE da fatia de uma conta varre a página inteira
/// do índice — inclusive as linhas das outras contas de teste — e as escritas
/// travam uma na outra. Em produção a tabela é grande e a fatia de cada conta
/// cai numa faixa só dela; além disso, duas coletas da mesma conta, plataforma
/// e dia nunca correm juntas, porque a fila serializa por `rate_key`.
/// </summary>
[CollectionDefinition("persist-local", DisableParallelization = true)]
public sealed class PersistLocalCollection
{
}
