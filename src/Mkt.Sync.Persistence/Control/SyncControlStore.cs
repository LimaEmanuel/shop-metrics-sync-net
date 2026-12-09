using Mkt.Sync.Core.Control;
using Mkt.Sync.Persistence.Ecommerce;
using MySqlConnector;

namespace Mkt.Sync.Persistence.Control;

/// <summary>
/// Lê a chave em <c>sync_control</c>. Leitura pura: nada aqui escreve na linha —
/// virar a chave é um UPDATE feito à mão, de propósito.
/// </summary>
public sealed class SyncControlStore
{
    private readonly SyncDatabase _database;

    public SyncControlStore(SyncDatabase database)
    {
        _database = database;
    }

    /// <summary>
    /// Devolve o dono atual. Antes de a migration de <c>sync_control</c> existir
    /// (erro 1146, tabela desconhecida) vale o que já valia: o Next é o dono.
    /// Falha de conexão não é tratada aqui — quem chama decide, porque banco fora
    /// do ar não é o mesmo que a chave ter virado.
    /// </summary>
    public async Task<SyncOwner> ReadOwnerAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _database.ReadAsync(
                static async (connection, token) =>
                {
                    var rows = await Sql.QueryAsync(
                        connection,
                        "SELECT owner FROM sync_control WHERE id = 1",
                        [],
                        static reader => reader.IsDBNull(0) ? null : reader.GetString(0),
                        token);
                    return SyncOwners.Parse(rows.Count > 0 ? rows[0] : null);
                },
                cancellationToken);
        }
        catch (MySqlException ex) when (ex.Number == 1146)
        {
            return SyncOwner.Next;
        }
    }
}
