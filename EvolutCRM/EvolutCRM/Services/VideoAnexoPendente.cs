namespace EvolutCRM.Services;

/// <summary>
/// "Enviar" na tela Vídeos: guarda qual vídeo deve ser anexado quando o ticket/card de destino abrir
/// (ou, se a aba já estiver aberta, avisa na hora). Um por sessão do navegador (scoped).
/// </summary>
public sealed class VideoAnexoPendente
{
    public sealed record Pedido(string Destino, int Id, int CodigoVideo);

    private Pedido? _pedido;

    /// <summary>Disparado quando um novo vídeo fica pendente (para a aba já aberta anexar).</summary>
    public event Action? Chegou;

    public void Definir(string destino, int id, int codigoVideo)
    {
        _pedido = new Pedido(destino, id, codigoVideo);
        Chegou?.Invoke();
    }

    /// <summary>Se houver vídeo pendente para este ticket/card, devolve o código e limpa.</summary>
    public int? Consumir(string destino, int id)
    {
        var p = _pedido;
        if (p is null || p.Destino != destino || p.Id != id || id <= 0) return null;
        _pedido = null;
        return p.CodigoVideo;
    }
}
