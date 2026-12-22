using Dapper;
using EvolutTech.Comercial;
using Microsoft.Data.SqlClient;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;

namespace EvolutCRM.Services;

// Excel "Tributação (contador)": produtos com tributação, reforma tributária, benefício fiscal e EAN.
// Usa a view dbo.vw_ProdutoTributacao quando ela existe atualizada no banco da loja; senão roda a mesma definição aqui,
// deixando vazias as colunas que o banco ainda não tem (versões antigas).
public sealed partial class EvolutVpnService
{
    internal const int LimiteTributacao = 500_000;
    internal sealed record ArquivoTributacao(byte[] Bytes, int Linhas, bool Cortado, bool PelaView);

    private static readonly (string Tabela, string Coluna, string Nome)[] ColunasTributacao =
    [
        ("prd","Codigo","Codigo"),("prd","Descricao","Descricao"),("prd","Unidade","Unidade"),("prd","NCM","NCM"),("prd","CEST","CEST"),
        ("prd","CSTPISCOFINS","CSTPISCOFINS"),("prd","Ativo","Ativo"),
        ("tr","ICMS","ICMS"),("tr","ICMSST","ICMSST"),("tr","RedICMSST","RedICMSST"),("tr","IVA","IVA"),("tr","CSTIPI","CSTIPI"),
        ("tr","IPI","IPI"),("tr","CFOP","CFOP"),("tr","CSOSN","CST_CSOSN"),("tr","UF","UF"),("tr","NomeTipoNotaFiscal","NomeTipoNotaFiscal"),
        ("tr","NomeTipoContribuinte","NomeTipoContribuinte"),("tr","CodEmp","CodEmp"),
        ("prd","CodCSTIBSCBC","CodCSTIBSCBC"),("prd","CodClassificacaoTributaria","CodClassificacaoTributaria"),("tr","AliquotaIBSUF","AliquotaIBSUF"),
        ("tr","CodigoBeneficioFiscal","CodigoBeneficioFiscal"),
        ("e","EAN","EAN"),
    ];

    internal async Task<ArquivoTributacao> ExcelTributacao(Catalogo catalogo, CancellationToken ct)
    {
        var a = catalogo.Destino;
        if (!EmUso.TryAdd(a.Id, 0)) throw new Aviso("Já há uma consulta neste servidor. Aguarde a conclusão.");
        try
        {
            await AutorizarQuery(a.Empresa, a.Usuario, QueryComando.Acao.Consultar, catalogo.Ticket, a.Cliente, ct);
            var (atual, cifra) = await ResolverQuery(a.Empresa, a.Cliente, a.Id, a.Usuario, ct);
            if (atual != a) throw new Aviso("Destino alterado. Feche e reabra a Query.");
            await using var db = BancoLoja.Criar(a.Ip, a.Banco, a.Porta, a.Id, cifra, a.Instancia);
            await ConectarQuery(db, a, ct);
            var (sql, pelaView) = await MontarTributacao(db, a, ct);
            await using var log = Abrir();
            long id = await IniciarLog(log, a, "vw_ProdutoTributacao", QueryComando.Acao.Consultar, sql, "", false, ct, true);
            try
            {
                await db.ExecuteAsync(new CommandDefinition("SET DEADLOCK_PRIORITY LOW; SET LOCK_TIMEOUT 10000;", commandTimeout: 5, cancellationToken: ct));
                using var cmd = new SqlCommand(sql, db) { CommandTimeout = 150 };
                await using var r = await cmd.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess, ct);
                var arquivo = await PlanilhaTributacao(r, a, pelaView, ct);
                await FecharLog(log, id, "Excel gerado", arquivo.Linhas);
                return arquivo;
            }
            catch
            {
                try { await FecharLog(log, id, "Não concluída", null); } catch (SqlException) { }
                throw;
            }
        }
        finally { EmUso.TryRemove(a.Id, out _); }
    }

    private static async Task<(string Sql, bool PelaView)> MontarTributacao(SqlConnection db, DestinoQuery a, CancellationToken ct)
    {
        var info = await db.QueryAsync<(string Tabela, string Coluna)>(new CommandDefinition("""
            SELECT CASE WHEN DB_NAME()=@Banco AND @@SERVICENAME=@Instancia THEN 'ok' ELSE 'outro' END, ''
            UNION ALL SELECT o.name, c.name FROM sys.columns c JOIN sys.objects o ON o.object_id=c.object_id
            WHERE o.object_id IN (OBJECT_ID(N'dbo.Produto',N'U'),OBJECT_ID(N'dbo.TributacaoD',N'U'),OBJECT_ID(N'dbo.EAN',N'U'),OBJECT_ID(N'dbo.vw_ProdutoTributacao',N'V'))
            """, new { a.Banco, a.Instancia }, commandTimeout: 8, cancellationToken: ct));
        var lista = info.ToList();
        if (lista.Count == 0 || lista[0].Tabela != "ok") throw new Aviso("Banco ou instância diferente da configuração do Help.");
        bool Tem(string tabela, string coluna) => lista.Any(x => x.Tabela.Equals(tabela, StringComparison.OrdinalIgnoreCase) && x.Coluna.Equals(coluna, StringComparison.OrdinalIgnoreCase));
        // A view da loja vale quando já está atualizada (tem todas as colunas, inclusive as da reforma tributária);
        // view antiga ou ausente: roda a definição atual aqui
        if (ColunasTributacao.All(c => Tem("vw_ProdutoTributacao", c.Nome)))
            return ("SELECT * FROM dbo.vw_ProdutoTributacao ORDER BY 1 OPTION (MAXDOP 1)", true);
        if (!Tem("Produto", "Codigo") || !Tem("Produto", "CodTributacao") || !Tem("TributacaoD", "CodTributacaoC"))
            throw new Aviso("Este banco não tem as tabelas Produto e TributacaoD no formato do Comercial.");
        bool ean = Tem("EAN", "CodProduto") && Tem("EAN", "EAN");
        var nomes = new Dictionary<string, string> { ["prd"] = "Produto", ["tr"] = "TributacaoD", ["e"] = "EAN" };
        var campos = ColunasTributacao.Select(c =>
            (c.Tabela == "e" ? ean : Tem(nomes[c.Tabela], c.Coluna)) ? $"{c.Tabela}.[{c.Coluna}] AS [{c.Nome}]" : $"CONVERT(varchar(1),NULL) AS [{c.Nome}]");
        var sql = "SELECT " + string.Join(", ", campos) + """

             FROM dbo.Produto prd
             INNER JOIN dbo.TributacaoD tr ON tr.CodTributacaoC = prd.CodTributacao
            """ + (ean ? "\n LEFT JOIN dbo.EAN e ON e.CodProduto = prd.Codigo" : "") + "\n ORDER BY prd.Codigo OPTION (MAXDOP 1)";
        return (sql, false);
    }

    private static async Task<ArquivoTributacao> PlanilhaTributacao(System.Data.Common.DbDataReader r, DestinoQuery a, bool pelaView, CancellationToken ct)
    {
        const string Ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        int colunas = r.FieldCount;
        var nomes = Enumerable.Range(0, colunas).Select(r.GetName).ToArray();
        // Número de verdade só para valores (alíquotas, percentuais, códigos inteiros curtos).
        // NCM, CEST, EAN, CST e afins ficam como texto para não perder zero à esquerda.
        var numero = Enumerable.Range(0, colunas).Select(i =>
        {
            var t = r.GetFieldType(i);
            return t == typeof(decimal) || t == typeof(double) || t == typeof(float) || t == typeof(int) || t == typeof(short) || t == typeof(byte);
        }).ToArray();
        int linhas = 0; bool cortado = false;
        using var saida = new MemoryStream();
        using (var zip = new ZipArchive(saida, ZipArchiveMode.Create, true))
        {
            void Parte(string nome, string conteudo)
            {
                using var w = new StreamWriter(zip.CreateEntry(nome, CompressionLevel.Fastest).Open(), new UTF8Encoding(false));
                w.Write(conteudo);
            }
            Parte("[Content_Types].xml", """
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
                  <Default Extension="xml" ContentType="application/xml"/>
                  <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>
                  <Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
                  <Override PartName="/xl/worksheets/sheet2.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
                  <Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/>
                </Types>
                """);
            Parte("_rels/.rels", """
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>
                </Relationships>
                """);
            Parte("xl/workbook.xml", """
                <workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
                  <sheets><sheet name="Tributação" sheetId="1" r:id="rId1"/><sheet name="Informações" sheetId="2" r:id="rId2"/></sheets>
                </workbook>
                """);
            Parte("xl/_rels/workbook.xml.rels", """
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/>
                  <Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet2.xml"/>
                  <Relationship Id="rId3" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/>
                </Relationships>
                """);
            Parte("xl/styles.xml", """
                <styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
                <fonts count="2"><font><sz val="11"/><name val="Calibri"/></font><font><b/><color rgb="FFFFFFFF"/><sz val="11"/><name val="Calibri"/></font></fonts>
                <fills count="3"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill><fill><patternFill patternType="solid"><fgColor rgb="FF156494"/><bgColor indexed="64"/></patternFill></fill></fills>
                <borders count="1"><border/></borders><cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs>
                <cellXfs count="2"><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/><xf numFmtId="0" fontId="1" fillId="2" borderId="0" xfId="0" applyFill="1" applyFont="1"/></cellXfs>
                <cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles></styleSheet>
                """);

            static string Limpo(string v) => string.Concat(v.EnumerateRunes().Where(x => x.Value > 65535 || XmlConvert.IsXmlChar((char)x.Value)));
            static string Coluna(int n) { string s = ""; for (; n > 0; n = (n - 1) / 26) s = (char)('A' + (n - 1) % 26) + s; return s; }

            await using (var stream = zip.CreateEntry("xl/worksheets/sheet1.xml", CompressionLevel.Fastest).Open())
            using (var x = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = new UTF8Encoding(false) }))
            {
                void Abrir(string n) => x.WriteStartElement(n, Ns);
                void A(string n, string v) => x.WriteAttributeString(n, v);
                void Fim() => x.WriteEndElement();
                void Texto(string v)
                {
                    A("t", "inlineStr"); Abrir("is"); Abrir("t");
                    x.WriteAttributeString("xml", "space", "http://www.w3.org/XML/1998/namespace", "preserve");
                    x.WriteString(Limpo(v)); Fim(); Fim();
                }
                Abrir("worksheet");
                Abrir("sheetViews"); Abrir("sheetView"); A("workbookViewId", "0"); Abrir("pane"); A("ySplit", "1"); A("topLeftCell", "A2"); A("state", "frozen"); Fim(); Fim(); Fim();
                Abrir("cols");
                for (int i = 0; i < colunas; i++)
                {
                    var n = nomes[i];
                    int largura = n.Contains("Descricao", StringComparison.OrdinalIgnoreCase) ? 50
                        : n.StartsWith("Nome", StringComparison.OrdinalIgnoreCase) ? 30 : Math.Clamp(n.Length + 4, 12, 28);
                    Abrir("col"); A("min", (i + 1).ToString()); A("max", (i + 1).ToString()); A("width", largura.ToString()); A("customWidth", "1"); Fim();
                }
                Fim();
                // Referência em toda célula (A2, B2...): célula vazia é pulada e o resto não pode "andar" para a esquerda
                var letras = Enumerable.Range(1, colunas).Select(Coluna).ToArray();
                Abrir("sheetData");
                Abrir("row"); A("r", "1");
                for (int i = 0; i < colunas; i++) { Abrir("c"); A("r", letras[i] + "1"); A("s", "1"); Texto(nomes[i]); Fim(); }
                Fim();
                while (await r.ReadAsync(ct))
                {
                    if (linhas >= LimiteTributacao) { cortado = true; break; }
                    linhas++;
                    Abrir("row"); A("r", (linhas + 1).ToString());
                    for (int i = 0; i < colunas; i++)
                    {
                        if (await r.IsDBNullAsync(i, ct)) continue;
                        object v = r.GetValue(i);
                        Abrir("c"); A("r", letras[i] + (linhas + 1));
                        if (numero[i])
                            x.WriteElementString("v", Ns, Convert.ToString(v, CultureInfo.InvariantCulture));
                        else
                            Texto(v switch
                            {
                                DateTime d => d.TimeOfDay == TimeSpan.Zero ? d.ToString("dd/MM/yyyy") : d.ToString("dd/MM/yyyy HH:mm"),
                                byte[] b => Convert.ToHexString(b),
                                _ => Convert.ToString(v, CultureInfo.InvariantCulture) ?? ""
                            });
                        Fim();
                    }
                    Fim();
                }
                Fim();
                Abrir("autoFilter"); A("ref", "A1:" + Coluna(colunas) + (linhas + 1)); Fim();
                Fim();
            }

            await using (var stream = zip.CreateEntry("xl/worksheets/sheet2.xml", CompressionLevel.Fastest).Open())
            using (var x = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = new UTF8Encoding(false) }))
            {
                string[][] info =
                [
                    ["Informação", "Valor"],
                    ["Código do cliente", a.Cliente.ToString()],
                    ["Banco", a.Banco],
                    ["Gerado em", DateTime.Now.ToString("dd/MM/yyyy HH:mm")],
                    ["Gerado por", a.Usuario],
                    ["Origem", pelaView ? "View dbo.vw_ProdutoTributacao da loja" : "Consulta padrão do Help (a loja não tem a view vw_ProdutoTributacao atualizada)"],
                    ["Produtos (linhas)", linhas.ToString("N0", new CultureInfo("pt-BR"))],
                    ["Observação", cortado ? $"Arquivo limitado a {LimiteTributacao:N0} linhas." : "Produto com mais de um código de barras aparece uma vez para cada EAN."],
                ];
                x.WriteStartElement("worksheet", Ns);
                x.WriteStartElement("cols", Ns);
                foreach (var (i, w) in new[] { (1, 24), (2, 70) })
                {
                    x.WriteStartElement("col", Ns); x.WriteAttributeString("min", i.ToString()); x.WriteAttributeString("max", i.ToString());
                    x.WriteAttributeString("width", w.ToString()); x.WriteAttributeString("customWidth", "1"); x.WriteEndElement();
                }
                x.WriteEndElement();
                x.WriteStartElement("sheetData", Ns);
                for (int l = 0; l < info.Length; l++)
                {
                    x.WriteStartElement("row", Ns); x.WriteAttributeString("r", (l + 1).ToString());
                    foreach (var v in info[l])
                    {
                        x.WriteStartElement("c", Ns);
                        if (l == 0) x.WriteAttributeString("s", "1");
                        x.WriteAttributeString("t", "inlineStr");
                        x.WriteStartElement("is", Ns); x.WriteElementString("t", Ns, Limpo(v)); x.WriteEndElement();
                        x.WriteEndElement();
                    }
                    x.WriteEndElement();
                }
                x.WriteEndElement(); x.WriteEndElement();
            }
        }
        return new(saida.ToArray(), linhas, cortado, pelaView);
    }
}
