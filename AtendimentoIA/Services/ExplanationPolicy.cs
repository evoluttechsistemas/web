using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace EvolutTech.IA.Painel.Services;

public static class ExplanationPolicy
{
    public static bool IsClarification(string question) => Regex.IsMatch(KnowledgeSearch.Normalize(question),
        @"\b(nao entendi|nao consegui entender|nao compreendi|nao ficou claro|nao resolveu|nao funcionou|continua o problema|continuo com duvida|ainda tenho duvida|confuso|confusa|explique melhor|explica melhor|mostre.*(?:fluxo|imagem)|mostrar.*(?:fluxo|imagem)|passo a passo)\b|^(?:nao|ainda nao)[.! ]*$");

    /// <summary>Pediu a tela/imagem com todas as letras ("manda a imagem", "mostra a tela", "tem print?").</summary>
    public static bool AsksImage(string question) => Regex.IsMatch(KnowledgeSearch.Normalize(question),
        @"\b(imagem|imagens|print|prints|foto|figura|ilustra\w*|desenh\w*)\b|\b(mostr\w*|ver|veja|exib\w*|manda\w*|envi\w*)\b.{0,25}\btela\b|\bcomo (e|fica) a tela\b");

    /// <summary>Pergunta curta de imagem logo depois de uma resposta: é sobre o assunto anterior ("manda a imagem disso").</summary>
    private static bool ImageFollowUp(SimulationRequest request) =>
        request.History is { Count: > 0 } && AsksImage(request.Question) && KnowledgeSearch.Normalize(request.Question).Length <= 80;

    public static ExplanationFormat Format(SimulationRequest request)
    {
        // Imagem logo de cara quando pedem, ou quando a pergunta é de caminho/tela ("onde fica", "como acesso", "configurar"):
        // antes só chegava na imagem depois de dois "não entendi" (texto → fluxo → imagem).
        if(AsksImage(request.Question)) return ExplanationFormat.Image;
        var previous=request.History?.LastOrDefault();
        if(previous is null) return ApplicationInspectionService.NeedsNavigation(request.Question)?ExplanationFormat.Image:ExplanationFormat.Text;
        if(!IsClarification(request.Question))
            return ApplicationInspectionService.NeedsNavigation(request.Question)?ExplanationFormat.Image:ExplanationFormat.Text;
        // "não entendi": vai direto para a imagem (o fluxo em passos já vem junto dela)
        return ExplanationFormat.Image;
    }

    public static string Topic(SimulationRequest request)
    {
        if(!IsClarification(request.Question)&&!ImageFollowUp(request)) return request.Question;
        var previous=request.History?.LastOrDefault();
        return previous is null?request.Question:!string.IsNullOrWhiteSpace(previous.Topic)?previous.Topic:
            request.History!.LastOrDefault(t=>!IsClarification(t.Question))?.Question??request.Question;
    }

}
