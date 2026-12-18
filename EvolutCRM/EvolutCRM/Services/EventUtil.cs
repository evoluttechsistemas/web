using Microsoft.AspNetCore.Components;

namespace EvolutCRM.Services;

/// <summary>
/// Evento que NÃO redesenha o componente sozinho (padrão da documentação do Blazor).
/// Usado na digitação dos chats: cada tecla só guarda o texto, sem redesenhar a conversa inteira.
/// Quem precisa mostrar algo chama StateHasChanged() por conta própria.
/// </summary>
public static class EventUtil
{
    public static Action<T> AsNonRenderingEventHandler<T>(Action<T> callback) => new SyncReceiver<T>(callback).Invoke;
    public static Func<T, Task> AsNonRenderingEventHandler<T>(Func<T, Task> callback) => new AsyncReceiver<T>(callback).Invoke;

    private sealed record SyncReceiver<T>(Action<T> Callback) : ReceiverBase { public void Invoke(T arg) => Callback(arg); }
    private sealed record AsyncReceiver<T>(Func<T, Task> Callback) : ReceiverBase { public Task Invoke(T arg) => Callback(arg); }
    private record ReceiverBase : IHandleEvent
    {
        public Task HandleEventAsync(EventCallbackWorkItem item, object? arg) => item.InvokeAsync(arg);
    }
}
