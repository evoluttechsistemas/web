using Microsoft.AspNetCore.Components.Server.Circuits;

namespace EvolutCRM.Services;

/// <summary>
/// Sabe se a conexão do navegador com o HELP está ativa.
/// Quando a pessoa fecha a aba, a internet cai ou o celular bloqueia, o Blazor guarda a sessão
/// por alguns minutos esperando a volta. Nesse tempo os laços (tickets, cards, chat, menu)
/// ficavam consultando o banco para ninguém ver; agora eles esperam a conexão voltar.
/// </summary>
public sealed class CircuitoEstado : CircuitHandler
{
    private volatile bool _conectado = true;

    public bool Conectado => _conectado;

    public override Task OnConnectionDownAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        _conectado = false;
        return Task.CompletedTask;
    }

    public override Task OnConnectionUpAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        _conectado = true;
        return Task.CompletedTask;
    }
}
