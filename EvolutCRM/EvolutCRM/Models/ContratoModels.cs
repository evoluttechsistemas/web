namespace EvolutCRM.Models;

/// <summary>Modelo (texto base) de contrato, com variáveis {{...}} preenchidas ao gerar para um cliente.</summary>
public sealed class ContratoModelo
{
    public int Codigo { get; set; }
    public string Titulo { get; set; } = "";
    public string Conteudo { get; set; } = "";
    public bool Ativo { get; set; } = true;
    public DateTime DataHora { get; set; }
    public string Usuario { get; set; } = "";
    public DateTime? DataHoraAlteracao { get; set; }
    public string? UsuarioAlteracao { get; set; }
    public int QtdContratos { get; set; }
}

/// <summary>Linha da lista de contratos enviados.</summary>
public sealed class ContratoResumo
{
    public int Codigo { get; set; }
    public int CodCliente { get; set; }
    public string NomeCliente { get; set; } = "";
    public string Titulo { get; set; } = "";
    public string Status { get; set; } = "PENDENTE";
    public decimal ValorMensalidade { get; set; }
    public string Telefone { get; set; } = "";
    public string Token { get; set; } = "";
    public DateTime DataCriacao { get; set; }
    public string UsuarioCriacao { get; set; } = "";
    public DateTime? DataEnvio { get; set; }
    public DateTime? DataVisualizacao { get; set; }
    public DateTime? DataAssinatura { get; set; }
    public DateTime ExpiraEm { get; set; }
    public string? AssinanteNome { get; set; }
    public string? AssinanteDocumento { get; set; }
    public string? DocumentoCadastro { get; set; }

    /// <summary>PENDENTE vencido aparece como EXPIRADO (o banco continua PENDENTE).</summary>
    public string StatusExibicao => Status == "PENDENTE" && ExpiraEm < DateTime.Now ? "EXPIRADO" : Status;

    /// <summary>Assinou com CPF/CNPJ diferente do cadastro (ex.: sócio com CPF numa empresa com CNPJ).</summary>
    public bool DocumentoDiferente =>
        Status == "ASSINADO" && !string.IsNullOrWhiteSpace(DocumentoCadastro) && !string.IsNullOrWhiteSpace(AssinanteDocumento)
        && DocumentoCadastro != AssinanteDocumento;
}

/// <summary>Contrato completo (página pública e detalhe na administração).</summary>
public sealed class ContratoDetalhe
{
    public int Codigo { get; set; }
    public int CodEmp { get; set; }
    public int CodCliente { get; set; }
    public string NomeCliente { get; set; } = "";
    public string Titulo { get; set; } = "";
    public string Conteudo { get; set; } = "";
    public string HashDocumento { get; set; } = "";
    public string Status { get; set; } = "PENDENTE";
    public decimal ValorMensalidade { get; set; }
    public string Telefone { get; set; } = "";
    public int CodInstancia { get; set; }
    public string Token { get; set; } = "";
    public DateTime DataCriacao { get; set; }
    public string UsuarioCriacao { get; set; } = "";
    public DateTime? DataEnvio { get; set; }
    public DateTime? DataVisualizacao { get; set; }
    public DateTime ExpiraEm { get; set; }
    public DateTime? DataAssinatura { get; set; }
    public string? AssinanteNome { get; set; }
    public string? AssinanteDocumento { get; set; }
    public string? AssinanteIp { get; set; }
    public string? AssinanteNavegador { get; set; }
    public string? DocumentoCadastro { get; set; }
    public DateTime? DataCancelamento { get; set; }
    public string? UsuarioCancelamento { get; set; }
    public string? MotivoCancelamento { get; set; }
    public List<ContratoEvento> Eventos { get; set; } = new();

    public bool Expirado => Status == "PENDENTE" && ExpiraEm < DateTime.Now;
    public string StatusExibicao => Expirado ? "EXPIRADO" : Status;
    public string TelefoneMascarado => ContratoTexto.MascararTelefone(Telefone);
}

public sealed class ContratoEvento
{
    public DateTime DataHora { get; set; }
    public string Tipo { get; set; } = "";
    public string? Detalhe { get; set; }
    public string? Ip { get; set; }
    public string? Navegador { get; set; }
}

public sealed class ContratoClienteBusca
{
    public int Codigo { get; set; }
    public string Nome { get; set; } = "";
    public string? Apelido { get; set; }
    public string? Documento { get; set; }
    public decimal ValorMensalidade { get; set; }
    public string? Celular { get; set; }
    public string? Telefone { get; set; }
    public int? DiaVencimentoPadrao { get; set; }
}

public sealed class ContratoInstancia
{
    public int Codigo { get; set; }
    public string Nome { get; set; } = "";
}

/// <summary>Resposta das ações da página pública (enviar código / assinar).</summary>
public sealed record ContratoResultado(bool Ok, string Mensagem);

public sealed record ContratoCriado(int Codigo, string Link, bool EnviadoWhatsApp, string? AvisoEnvio);

/// <summary>Utilidades de texto dos contratos (documento, telefone, valor por extenso).</summary>
public static class ContratoTexto
{
    public static string SoNumeros(string? s) => new((s ?? "").Where(char.IsDigit).ToArray());

    public static string FormatarDocumento(string? doc)
    {
        var d = SoNumeros(doc);
        return d.Length switch
        {
            11 => $"{d[..3]}.{d[3..6]}.{d[6..9]}-{d[9..]}",
            14 => $"{d[..2]}.{d[2..5]}.{d[5..8]}/{d[8..12]}-{d[12..]}",
            _ => doc?.Trim() ?? ""
        };
    }

    public static string MascararTelefone(string? tel)
    {
        var d = SoNumeros(tel);
        return d.Length >= 4 ? $"(**) *****-{d[^4..]}" : "não informado";
    }

    public static string MascararDocumento(string? doc)
    {
        var d = SoNumeros(doc);
        if (d.Length == 11) return $"***.{d[3..6]}.{d[6..9]}-**";
        if (d.Length == 14) return $"{d[..2]}.{d[2..5]}.{d[5..8]}/{d[8..12]}-**";
        return "";
    }

    public static bool CpfValido(string cpf)
    {
        var d = SoNumeros(cpf);
        if (d.Length != 11 || d.Distinct().Count() == 1) return false;
        int Dig(int n) { var s = 0; for (int i = 0; i < n; i++) s += (d[i] - '0') * (n + 1 - i); var r = s % 11; return r < 2 ? 0 : 11 - r; }
        return Dig(9) == d[9] - '0' && Dig(10) == d[10] - '0';
    }

    public static bool CnpjValido(string cnpj)
    {
        var d = SoNumeros(cnpj);
        if (d.Length != 14 || d.Distinct().Count() == 1) return false;
        int[] p1 = { 5, 4, 3, 2, 9, 8, 7, 6, 5, 4, 3, 2 }, p2 = { 6, 5, 4, 3, 2, 9, 8, 7, 6, 5, 4, 3, 2 };
        int Dig(int[] p) { var s = 0; for (int i = 0; i < p.Length; i++) s += (d[i] - '0') * p[i]; var r = s % 11; return r < 2 ? 0 : 11 - r; }
        return Dig(p1) == d[12] - '0' && Dig(p2) == d[13] - '0';
    }

    public static bool DocumentoValido(string? doc)
    {
        var d = SoNumeros(doc);
        return d.Length == 11 ? CpfValido(d) : d.Length == 14 && CnpjValido(d);
    }

    // ---------- valor por extenso (reais) ----------
    private static readonly string[] Unidades = { "", "um", "dois", "três", "quatro", "cinco", "seis", "sete", "oito", "nove",
        "dez", "onze", "doze", "treze", "quatorze", "quinze", "dezesseis", "dezessete", "dezoito", "dezenove" };
    private static readonly string[] Dezenas = { "", "", "vinte", "trinta", "quarenta", "cinquenta", "sessenta", "setenta", "oitenta", "noventa" };
    private static readonly string[] Centenas = { "", "cento", "duzentos", "trezentos", "quatrocentos", "quinhentos", "seiscentos",
        "setecentos", "oitocentos", "novecentos" };

    private static string AteMil(int n)
    {
        if (n == 0) return "";
        if (n == 100) return "cem";
        var partes = new List<string>();
        if (n >= 100) { partes.Add(Centenas[n / 100]); n %= 100; }
        if (n >= 20) { partes.Add(Dezenas[n / 10]); n %= 10; }
        if (n > 0) partes.Add(Unidades[n]);
        return string.Join(" e ", partes);
    }

    private static string Inteiro(long n)
    {
        if (n == 0) return "zero";
        var grupos = new List<(long Valor, string Sing, string Plur)>
        {
            (n / 1_000_000_000 % 1000, "bilhão", "bilhões"),
            (n / 1_000_000 % 1000, "milhão", "milhões"),
            (n / 1000 % 1000, "mil", "mil"),
            (n % 1000, "", "")
        };
        var partes = new List<string>();
        for (int i = 0; i < grupos.Count; i++)
        {
            var (v, s, p) = grupos[i];
            if (v == 0) continue;
            var txt = (i == 2 && v == 1) ? "mil" : AteMil((int)v) + (s.Length > 0 ? " " + (v == 1 ? s : p) : "");
            partes.Add(txt.Trim());
        }
        if (partes.Count == 1) return partes[0];
        // "e" antes do último grupo quando ele é < 100 ou centena redonda (mil e cem, dois mil e cinquenta)
        var ultimo = n % 1000;
        var sep = ultimo > 0 && (ultimo < 100 || ultimo % 100 == 0) ? " e " : " ";
        return string.Join(" ", partes.Take(partes.Count - 1)) + sep + partes[^1];
    }

    public static string ValorPorExtenso(decimal valor)
    {
        valor = Math.Round(Math.Abs(valor), 2);
        var reais = (long)Math.Floor(valor);
        var centavos = (int)Math.Round((valor - reais) * 100);
        var partes = new List<string>();
        if (reais > 0)
        {
            var milhaoRedondo = reais >= 1_000_000 && reais % 1_000_000 == 0;
            partes.Add(Inteiro(reais) + (milhaoRedondo ? " de" : "") + (reais == 1 ? " real" : " reais"));
        }
        if (centavos > 0) partes.Add(AteMil(centavos) + (centavos == 1 ? " centavo" : " centavos"));
        return partes.Count == 0 ? "zero real" : string.Join(" e ", partes);
    }
}
