namespace Mkt.Sync.Core.Control;

/// <summary>
/// Quem é o dono da coleta agora. Mora na linha única de <c>sync_control</c>,
/// lida pelos dois motores: o Next (<c>src/lib/sync/sync-control.ts</c>) e este
/// worker. Virar a chave é um UPDATE; voltar atrás é o mesmo UPDATE ao contrário.
/// </summary>
public enum SyncOwner
{
    /// <summary>O pump da Vercel despacha. O worker fica ocioso.</summary>
    Next,

    /// <summary>O dispatcher deste worker despacha. O pump só reassume se o lock vencer.</summary>
    Worker,
}

public static class SyncOwners
{
    public const string NextValue = "next";
    public const string WorkerValue = "worker";

    /// <summary>
    /// Só o literal <c>worker</c> concede a posse ao worker. Tabela ausente,
    /// linha ausente, valor desconhecido ou nulo caem em <see cref="SyncOwner.Next"/>:
    /// a chave concede, nunca presume. O lado Next segue a mesma regra, então os
    /// dois motores nunca se acham donos ao mesmo tempo por causa de um valor torto.
    /// </summary>
    public static SyncOwner Parse(string? value)
    {
        return value is not null && value.Trim().Equals(WorkerValue, StringComparison.OrdinalIgnoreCase)
            ? SyncOwner.Worker
            : SyncOwner.Next;
    }

    public static string ToValue(SyncOwner owner)
        => owner == SyncOwner.Worker ? WorkerValue : NextValue;
}
