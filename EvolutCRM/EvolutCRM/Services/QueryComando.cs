using System.Globalization;
using System.Text.RegularExpressions;

namespace EvolutCRM.Services;

// Apenas a árvore reconstruída abaixo vira SQL. Nenhum trecho livre do editor é executado.
internal sealed class QueryComando
{
    /// <param name="Vinculo">Coluna com chave estrangeira de verdade no banco da loja (FOREIGN KEY).</param>
    internal sealed record Campo(string Tabela,string Nome,string Tipo,bool Chave,bool Editavel,int Bytes=0,bool Vinculo=false);
    internal enum Acao { Consultar, Alterar, Excluir }
    internal Acao Operacao {get;private set;}
    internal string Tabela {get;private set;}="";
    internal int Limite {get;private set;}
    internal string Leitura {get;private set;}="";
    internal string Escrita {get;private set;}="";
    /// <summary>Modo "alteração em massa" (botão na Query): UPDATE/DELETE sem exigir a chave primária no WHERE.</summary>
    internal bool Massa {get;}
    /// <summary>Em massa: quantos registros o filtro atinge (prévia e conferência antes de gravar).</summary>
    internal string Contagem {get;private set;}="";
    /// <summary>Em massa: colunas cujos valores antigos são guardados no Help para poder desfazer.</summary>
    internal string[] ColunasDesfazer {get;private set;}=[];
    internal const int LimiteMassa=20000;
    /// <summary>Botão "Todas as linhas": SELECT sem o limite de 200 (até este teto e ~40 MB de texto).</summary>
    internal const int LimiteTodas=100000;
    internal bool Todas {get;}
    internal List<object?> Valores {get;}=new();
    internal Dictionary<string,string> Mudancas {get;}=new(StringComparer.OrdinalIgnoreCase);
    internal string[] Campos {get;private set;}=[];
    internal string[] Chaves {get;private set;}=[];
    private readonly List<string> partes=new();
    internal IReadOnlyList<Campo> Estrutura=>colunas;
    private int limite=200;
    private readonly List<string> pedidos=new();
    private Campo[] colunas=[];
    private int pos;
    private string Atual=>pos<partes.Count?partes[pos]:"";
    private static EvolutVpnService.Aviso Erro(string s)=>new(s);
    private static readonly Regex Lex=new(
        @"\G(?:\s+|[nN]?'(?:[^']|'')*'|\[[\p{L}_][\p{L}\p{Nd}_]*\]|[\p{L}_][\p{L}\p{Nd}_]*|-?[0-9]+(?:\.[0-9]+)?|<>|>=|<=|!=|[(),.*;=<>])",
        RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(200));
    internal QueryComando(string texto,bool massa=false,bool todas=false)
    {
        Massa=massa;
        Todas=todas;
        if(todas)limite=LimiteTodas;
        if(string.IsNullOrWhiteSpace(texto)||texto.Length>6000)throw Erro("Informe um comando de até 6.000 caracteres.");
        int cursor=0;
        foreach(Match m in Lex.Matches(texto)){
            cursor+=m.Length;
            if(!char.IsWhiteSpace(m.Value[0]))partes.Add(m.Value);
        }
        if(cursor!=texto.Length||partes.Count>400)throw Erro("Comando extenso ou com símbolo não suportado. Use uma instrução sem comentários.");
        LerCabecalho();
    }
    private bool Aceitar(string p){
        if(!Atual.Equals(p,StringComparison.OrdinalIgnoreCase))return false;
        pos++;return true;
    }
    private void Exigir(string p){if(!Aceitar(p))throw Erro("Esperado "+p+" na posição "+(pos+1)+".");}
    private string Nome(){
        string n=Atual.Trim('[',']');
        if(n.Length==0||!(char.IsLetter(n[0])||n[0]=='_'))throw Erro("Informe o nome da tabela ou coluna.");
        pos++;return n;
    }
    private static string Id(string n)=>"["+n.Replace("]","]]")+"]";
    // Valor de antes como texto sem perder precisão (datas ISO, float com todas as casas)
    private static string Texto(string expr,string tipo)=>tipo.ToLowerInvariant() switch{
        "datetime" or "datetime2" or "smalldatetime" or "date" or "time" or "datetimeoffset"=>"CONVERT(nvarchar(max),"+expr+",126)",
        "float" or "real"=>"CONVERT(nvarchar(max),"+expr+",3)",
        "money" or "smallmoney"=>"CONVERT(nvarchar(max),"+expr+",2)",
        "timestamp" or "rowversion"=>"CONVERT(nvarchar(max),CONVERT(varbinary(8),"+expr+"),1)",
        _=>"CONVERT(nvarchar(max),"+expr+")"
    };
    private Campo Obter(string nome)=>colunas.SingleOrDefault(c=>StringComparer.OrdinalIgnoreCase.Equals(c.Nome,nome))
        ??throw Erro("Coluna inexistente ou indisponível nesta tabela.");
    private string Valor(bool admiteNulo=false){
        string v=Atual;
        if(admiteNulo&&Aceitar("NULL"))return "NULL";
        object valor;
        if(v.EndsWith("'"))valor=v[(v.IndexOf('\'')+1)..^1].Replace("''","'");
        else if(long.TryParse(v,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var inteiro))valor=inteiro;
        else if(v.Contains('.')&&v.Length<=28&&decimal.TryParse(v,NumberStyles.AllowLeadingSign|NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out var d))valor=d;
        else throw Erro("Use números com ponto decimal ou texto e datas entre aspas simples.");
        pos++;
        Valores.Add(valor);
        return "@p"+(Valores.Count-1);
    }
    private void LerCabecalho(){
        if(Aceitar("SELECT")){
            Operacao=Acao.Consultar;
            if(Aceitar("TOP")){
                bool parenteses=Aceitar("(");
                int teto=Todas?LimiteTodas:200;
                if(!int.TryParse(Atual,out limite)||limite<1||limite>teto)
                    throw Erro(Todas?$"TOP deve ser de 1 a {LimiteTodas:N0}.":"TOP deve ser de 1 a 200. Para mais linhas, ligue Todas as linhas.");
                pos++;if(parenteses)Exigir(")");
            }
            if(!Aceitar("*")){do{pedidos.Add(Nome());}while(Aceitar(","));}
            Exigir("FROM");
        }else if(Aceitar("UPDATE"))Operacao=Acao.Alterar;
        else if(Aceitar("DELETE")){Operacao=Acao.Excluir;Exigir("FROM");}
        else throw Erro("Use SELECT, UPDATE ou DELETE FROM.");
        var tabela=Nome();
        if(tabela.Equals("dbo",StringComparison.OrdinalIgnoreCase)&&Aceitar("."))tabela=Nome();
        Tabela=tabela;
    }
    internal void Preparar(Campo[] esquema){
        if(colunas.Length!=0)throw new InvalidOperationException();
        colunas=esquema.Where(c=>c.Tabela.Equals(Tabela,StringComparison.OrdinalIgnoreCase)).ToArray();
        if(colunas.Length==0)throw Erro("Tabela inexistente ou não permitida para consulta.");
        Tabela=colunas[0].Tabela;
        string alvo="[dbo]."+Id(Tabela);
        Chaves=colunas.Where(c=>c.Chave).Select(c=>c.Nome).ToArray();
        var definir=new List<string>();
        if(Operacao==Acao.Alterar){
            Exigir("SET");
            do{
                var c=Obter(Nome());
                // Bloqueia só chave primária, identidade/calculada e vínculo de verdade (FOREIGN KEY).
                // Antes bloqueava qualquer coluna que começasse com "Cod" (ex.: CodCSTIBSCBC, CodTributacao).
                if(!c.Editavel||c.Chave||c.Vinculo)
                    throw Erro($"A coluna {c.Nome} não pode ser alterada pela Query ({(c.Chave?"chave primária":c.Vinculo?"vínculo com outra tabela":"identidade ou calculada")}).");
                Exigir("=");
                if(!Mudancas.TryAdd(c.Nome,Atual))throw Erro("Coluna repetida.");
                definir.Add(Id(c.Nome)+" = "+Valor(true));
            }while(Aceitar(","));
        }
        bool escrita=Operacao!=Acao.Consultar;
        var filtros=new List<string>();
        var iguais=new HashSet<string>();
        if(Aceitar("WHERE")){
            do{
                var c=Obter(Nome());
                string op=Atual.ToUpperInvariant();
                if(Aceitar("IS")){
                    bool neg=Aceitar("NOT");Exigir("NULL");
                    filtros.Add(Id(c.Nome)+(neg?" IS NOT NULL":" IS NULL"));
                }else{
                    if(op is not ("=" or ">" or "<" or "<=" or ">=" or "<>" or "!=" or "LIKE"))throw Erro("Comparação não suportada.");
                    if(op=="=")iguais.Add(c.Nome);
                    pos++;
                    filtros.Add(Id(c.Nome)+" "+op+" "+Valor());
                }
            }while(Aceitar("AND"));
        }
        if(escrita&&!Massa&&(Chaves.Length==0||!Chaves.All(iguais.Contains)))
            throw Erro(Chaves.Length==0?"A tabela não possui chave primária disponível.":"Filtre por igualdade em toda a chave primária ("+string.Join(", ",Chaves)+").");
        string onde=filtros.Count==0?"":" WHERE "+string.Join(" AND ",filtros);
        string ordem="";
        if(!escrita&&Aceitar("ORDER")){
            Exigir("BY");
            var lista=new List<string>();
            do{
                var nome=Id(Obter(Nome()).Nome);
                if(Aceitar("DESC"))nome+=" DESC";else Aceitar("ASC");
                lista.Add(nome);
            }while(Aceitar(","));
            ordem=" ORDER BY "+string.Join(", ",lista);
        }
        Aceitar(";");
        if(pos!=partes.Count)throw Erro("Use um único comando. Confira filtros, ordenação e nomes das colunas.");
        bool massa=escrita&&Massa;
        if(massa){
            // Desfazer: chave + colunas alteradas (UPDATE com chave) ou todas as colunas liberadas (DELETE ou tabela sem chave)
            ColunasDesfazer=Operacao==Acao.Alterar&&Chaves.Length>0
                ?colunas.Where(c=>c.Chave||Mudancas.ContainsKey(c.Nome)).Select(c=>c.Nome).ToArray()
                :colunas.Select(c=>c.Nome).ToArray();
            pedidos.Clear();
            pedidos.AddRange(ColunasDesfazer);
        }
        Campos=pedidos.Count==0?colunas.Select(c=>c.Nome).ToArray():pedidos.Select(n=>Obter(n).Nome).ToArray();
        if(Campos.Distinct().Count()!=Campos.Length)throw Erro("Remova colunas repetidas.");
        // A projeção e o TOP limitam o tráfego antes de sair do SQL, inclusive para varchar(max).
        int largura=0;
        var projecao=new List<string>();
        foreach(var nome in Campos){
            var c=Obter(nome);
            bool texto=c.Tipo.ToLowerInvariant() is "char" or "nchar" or "varchar" or "nvarchar";
            int corte=escrita?1025:257;
            bool longo=texto&&(c.Bytes<=0||c.Bytes>=(c.Tipo.StartsWith("n",StringComparison.OrdinalIgnoreCase)?2:1)*corte);
            largura+=8+(texto?(longo?corte*2:c.Bytes):32);
            projecao.Add(longo?"LEFT(CONVERT(nvarchar(max),"+Id(nome)+"),"+corte+") AS "+Id(nome):Id(nome));
        }
        // Todas as linhas (só consulta): teto de linhas e de volume bem maiores; a tela mostra só o começo
        int maximo=Todas&&!escrita?Math.Min(LimiteTodas,40_000_000/largura):Math.Min(262144/ largura,5000/Campos.Length);
        if(maximo<(escrita?2:1))throw Erro("Registro muito largo. Selecione menos colunas.");
        Limite=massa?Math.Min(20,maximo):escrita?2:Math.Min(limite,maximo);
        Leitura="SELECT TOP ("+Limite+") "+string.Join(",",projecao)+" FROM "+alvo+onde+ordem+
            (escrita?"":" OPTION (MAXDOP 1)");
        if(massa){
            // Os valores de antes saem do próprio UPDATE/DELETE (OUTPUT deleted) e voltam como texto para o log de desfazer
            string acao=Operacao==Acao.Alterar?"UPDATE "+alvo+" SET "+string.Join(",",definir):"DELETE FROM "+alvo;
            var antes=ColunasDesfazer.Select((n,i)=>"c"+i+" nvarchar(max)");
            var saida=ColunasDesfazer.Select(n=>Texto("deleted."+Id(n),Obter(n).Tipo));
            Contagem="SELECT COUNT_BIG(*) FROM "+alvo+onde+";";
            Escrita="SET NOCOUNT ON; SET XACT_ABORT ON; DECLARE @antes TABLE("+string.Join(",",antes)+"); "+acao+
                " OUTPUT "+string.Join(",",saida)+" INTO @antes"+onde+"; SELECT * FROM @antes;";
        }else if(escrita){
            string acao=Operacao==Acao.Alterar?"UPDATE "+alvo+" SET "+string.Join(",",definir):"DELETE FROM "+alvo;
            Escrita="SET NOCOUNT ON; SET XACT_ABORT ON; DECLARE @afetadas TABLE(n int); "+acao+
                " OUTPUT 1 INTO @afetadas"+onde+"; SELECT COUNT(*) FROM @afetadas;";
        }
    }
}
