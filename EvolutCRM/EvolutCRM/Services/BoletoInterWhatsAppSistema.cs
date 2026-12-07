namespace EvolutCRM.Services;

public sealed partial class BoletoInterService
{
    /// <summary>
    /// Texto pelo WhatsApp sem exigir usuário do financeiro (usado pelos contratos: link, código e confirmação).
    /// Mesma integração e mesmas regras de número/instância da cobrança automática.
    /// </summary>
    public Task<string> EnviarTextoSistemaAsync(int empresa, int instancia, string telefone, string mensagem)
        => EnviarTextoInternoAsync(empresa, instancia, telefone, mensagem);
}
