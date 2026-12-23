using Dapper;
using EvolutTech.Comercial;
using Microsoft.Data.SqlClient;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace EvolutCRM.Services;

// SQL completo na Query: roda o texto como está no SQL Server da loja (JOIN, funções, CTE, INSERT, CREATE,
// EXEC, vários comandos, lotes separados por GO...), como no Management Studio.
// Continua: permissão do Help (consulta / alteração / exclusão), modo seguro (sem WHERE / TRUNCATE / DROP TABLE só com
// "Alteração em massa"), prévia das linhas afetadas antes de alterar, auditoria no Help e a conferência do banco da loja.
public sealed partial class EvolutVpnService
{
    internal sealed record GradeLivre(string[] Colunas, List<string?[]> Linhas, bool Cortada, bool Abreviada);
    internal sealed record ResultadoLivre(List<GradeLivre> Grades, List<string> Mensagens, string Erro, bool PrecisaConfirmar,
        string[] Comandos, bool Exclusao, TimeSpan Tempo, bool SomenteLeitura)
    {
        /// <summary>Prévia: linhas que o comando altera (calculado numa transação desfeita).</summary>
        public int? Afetadas { get; init; }
        public bool PreviaFeita { get; init; }
    }

    internal const int LivreLinhasPorGrade = 100_000;
    private const int LivreVolumeTotal = 40_000_000;
    private const int LivreTextoMaximo = 4000;

    // Comandos que mudam o banco (ou podem mudar): pedem confirmação e permissão de alteração
    private static readonly Regex LivreAltera = new(
        @"\b(INSERT|UPDATE|DELETE|MERGE|DROP|ALTER|TRUNCATE|CREATE|EXEC|EXECUTE|GRANT|REVOKE|DENY|BACKUP|RESTORE|DBCC|KILL|SHUTDOWN|RECONFIGURE|BULK|INTO|WRITETEXT|UPDATETEXT|OPENROWSET|OPENDATASOURCE|OPENQUERY|DISABLE|ENABLE|SP_[A-Z0-9_]+|XP_[A-Z0-9_]+)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex LivreExclui = new(@"^(DELETE|DROP|TRUNCATE)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex LivreLote = new(@"^[ \t]*GO[ \t]*(?:--.*)?$", RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant);

    /// <summary>Tira comentários, textos entre aspas e nomes entre colchetes/aspas duplas, para procurar só comandos.</summary>
    internal static string SoComandos(string sql)
    {
        var sb = new StringBuilder(sql.Length);
        for (int i = 0; i < sql.Length; i++)
        {
            char c = sql[i];
            char p = i + 1 < sql.Length ? sql[i + 1] : '\0';
            if (c == '-' && p == '-') { while (i < sql.Length && sql[i] != '\n') i++; sb.Append(' '); continue; }
            if (c == '/' && p == '*')
            {
                int nivel = 1; i += 2;
                while (i < sql.Length && nivel > 0)
                {
                    if (sql[i] == '/' && i + 1 < sql.Length && sql[i + 1] == '*') { nivel++; i += 2; }
                    else if (sql[i] == '*' && i + 1 < sql.Length && sql[i + 1] == '/') { nivel--; i += 2; }
                    else i++;
                }
                i--; sb.Append(' '); continue;
            }
            if (c == '\'' || c == '"' || c == '[')
            {
                char fim = c == '[' ? ']' : c;
                i++;
                while (i < sql.Length)
                {
                    if (sql[i] == fim) { if (i + 1 < sql.Length && sql[i + 1] == fim) { i += 2; continue; } break; }
                    i++;
                }
                sb.Append(" x "); continue;
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>Lotes separados por GO (linha só com GO), como no Management Studio.</summary>
    internal static List<string> LotesSql(string sql) =>
        LivreLote.Split(sql.Replace("\r\n", "\n")).Select(x => x.Trim()).Where(x => x.Length > 0).ToList();

    // Comandos que mexem fora do banco ou não rodam numa transação: sem prévia (iriam acontecer de verdade)
    private static readonly Regex LivreSemPrevia = new(
        @"^(EXEC|EXECUTE|BACKUP|RESTORE|DBCC|KILL|SHUTDOWN|RECONFIGURE|BULK|OPENROWSET|OPENDATASOURCE|OPENQUERY|XP_.*|SP_.*)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex LivreToken = new(@"[A-Za-z_@#][A-Za-z0-9_@#$]*|[()\;,]|[^\sA-Za-z0-9_@#$]", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> LivreInicio = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT","INSERT","UPDATE","DELETE","MERGE","CREATE","ALTER","DROP","TRUNCATE","EXEC","EXECUTE","DECLARE","SET",
        "IF","ELSE","BEGIN","END","WHILE","PRINT","RETURN","USE","WITH","COMMIT","ROLLBACK","RAISERROR","THROW","GRANT","DENY","REVOKE"
    };

    /// <summary>
    /// Alterações em massa no texto: UPDATE/DELETE sem WHERE, TRUNCATE TABLE e DROP TABLE/DATABASE.
    /// Lê só os comandos (sem textos e comentários) e respeita parênteses e ';'.
    /// </summary>
    internal static List<string> AlteracoesEmMassa(string sql)
    {
        var achados = new List<string>();
        foreach (var lote in LotesSql(sql))
        {
            var limpo = SoComandos(lote);
            var t = LivreToken.Matches(limpo).Select(m => m.Value.ToUpperInvariant()).ToList();
            int linhaBase = 1;
            int Linha(int idx)
            {
                // linha aproximada do comando no lote (para a mensagem)
                var m = LivreToken.Matches(limpo)[idx];
                return linhaBase + limpo[..m.Index].Count(c => c == '\n');
            }
            for (int i = 0; i < t.Count; i++)
            {
                string tk = t[i], antes = i > 0 ? t[i - 1] : "", depois = i + 1 < t.Count ? t[i + 1] : "";
                if (tk is "TRUNCATE" && depois == "TABLE") { achados.Add($"TRUNCATE TABLE (linha {Linha(i)})"); continue; }
                if (tk is "DROP" && depois is "TABLE" or "DATABASE" or "SCHEMA") { if (tk == "DROP") achados.Add($"DROP {depois} (linha {Linha(i)})"); continue; }
                if (tk is not ("UPDATE" or "DELETE")) continue;
                // não é comando: ON DELETE/UPDATE (chave estrangeira), FOR/AFTER UPDATE (trigger), GRANT UPDATE, UPDATE(col), UPDATE STATISTICS
                if (antes is "ON" or "FOR" or "AFTER" or "OF" or "," or "GRANT" or "DENY" or "REVOKE" or "INSTEAD" || depois is "(" or "STATISTICS") continue;
                bool where = false; int d = 0;
                for (int j = i + 1; j < t.Count; j++)
                {
                    var x = t[j];
                    if (x == "(") { d++; continue; }
                    if (x == ")") { if (d == 0) break; d--; continue; }
                    if (d > 0) continue;
                    if (x == ";") break;
                    if (x == "WHERE") { where = true; break; }
                    if (x == "SET" && tk == "UPDATE") continue;
                    if (x == "WITH" && j + 1 < t.Count && t[j + 1] == "(") continue; // dica de tabela: WITH (ROWLOCK)
                    if (LivreInicio.Contains(x)) break;
                }
                if (!where) achados.Add($"{tk} sem WHERE (linha {Linha(i)})");
            }
        }
        return achados;
    }

    internal async Task<ResultadoLivre> RodarSqlLivre(Catalogo catalogo, string texto, bool confirmado, CancellationToken ct, bool massa = false)
    {
        texto = (texto ?? "").Trim();
        if (texto.Length == 0) throw new Aviso("Digite um comando.");
        if (texto.Length > 200_000) throw new Aviso("Comando muito grande (máximo de 200 mil caracteres).");
        var lotes = LotesSql(texto);
        if (lotes.Count == 0) throw new Aviso("Digite um comando.");

        var comandos = LivreAltera.Matches(SoComandos(texto)).Select(m => m.Value.ToUpperInvariant()).Distinct().ToArray();
        bool altera = comandos.Length > 0;
        bool exclui = comandos.Any(c => LivreExclui.IsMatch(c));
        if (altera && !catalogo.Permissoes.Alterar && !(exclui && catalogo.Permissoes.Excluir && comandos.All(c => LivreExclui.IsMatch(c))))
            throw new Aviso($"Seu usuário só pode consultar nesta loja. O comando tem {string.Join(", ", comandos)}.");
        if (exclui && !catalogo.Permissoes.Excluir)
            throw new Aviso($"Seu usuário não tem permissão de exclusão nesta loja ({string.Join(", ", comandos.Where(c => LivreExclui.IsMatch(c)))}).");
        // Modo seguro: alteração sem WHERE, TRUNCATE e DROP TABLE só com "Alteração em massa" ligada
        if (altera && !massa)
        {
            var emMassa = AlteracoesEmMassa(texto);
            if (emMassa.Count > 0)
                throw new Aviso("Alteração em massa bloqueada: " + string.Join("; ", emMassa) +
                    ". Coloque um WHERE ou ligue Alteração em massa para executar assim.");
        }
        // Prévia antes de alterar: roda tudo numa transação desfeita e conta as linhas afetadas
        bool semPrevia = altera && comandos.Any(c => LivreSemPrevia.IsMatch(c));
        bool previa = altera && !confirmado;
        if (previa && semPrevia)
            return new([], ["Prévia indisponível: o comando tem " + string.Join(", ", comandos.Where(c => LivreSemPrevia.IsMatch(c))) +
                ", que pode agir fora do banco (rodaria de verdade na prévia). Confira antes de executar."], "", true, comandos, exclui, TimeSpan.Zero, false);

        var a = catalogo.Destino;
        if (!EmUso.TryAdd(a.Id, 0)) throw new Aviso("Já há uma consulta neste servidor. Aguarde a conclusão.");
        try
        {
            var acao = exclui ? QueryComando.Acao.Excluir : altera ? QueryComando.Acao.Alterar : QueryComando.Acao.Consultar;
            await AutorizarQuery(a.Empresa, a.Usuario, acao, catalogo.Ticket, a.Cliente, ct);
            var (atual, cifra) = await ResolverQuery(a.Empresa, a.Cliente, a.Id, a.Usuario, ct);
            if (atual != a) throw new Aviso("Destino alterado. Feche e reabra a Query.");
            await using var db = BancoLoja.Criar(a.Ip, a.Banco, a.Porta, a.Id, cifra, a.Instancia);
            await ConectarQuery(db, a, ct);
            if (await db.ExecuteScalarAsync<int>(new CommandDefinition(
                    "SELECT CASE WHEN DB_NAME()=@Banco AND @@SERVICENAME=@Instancia THEN 1 ELSE 0 END",
                    new { a.Banco, a.Instancia }, commandTimeout: 8, cancellationToken: ct)) != 1)
                throw new Aviso("Banco ou instância diferente da configuração do Help.");

            // Prévia e usuário só de consulta: dentro de uma transação desfeita no fim (nada fica gravado)
            bool somenteLeitura = !catalogo.Permissoes.Alterar && !altera;
            bool desfazer = previa || somenteLeitura;
            var mensagens = new List<string>();
            var grades = new List<GradeLivre>();
            var contagens = new List<int>();
            db.InfoMessage += (_, e) => { foreach (SqlError x in e.Errors) if (!string.IsNullOrWhiteSpace(x.Message)) mensagens.Add(x.Message); };

            await using var log = Abrir();
            long id = await IniciarLog(log, a, "SQL completo", previa ? QueryComando.Acao.Consultar : acao, texto,
                previa ? "Prévia do SQL completo (desfeita)" : altera ? "SQL completo confirmado na Query" + (massa ? " (alteração em massa)" : "") : "",
                altera && !previa, ct);
            var relogio = System.Diagnostics.Stopwatch.StartNew();
            int volume = 0, linhasTotal = 0; string erro = ""; bool semTransacao = false;
            SqlTransaction? tx = desfazer ? (SqlTransaction)await db.BeginTransactionAsync(ct) : null;
            try
            {
                if (!altera)
                    await new SqlCommand("SET DEADLOCK_PRIORITY LOW;", db, tx) { CommandTimeout = 5 }.ExecuteNonQueryAsync(ct);
                for (int l = 0; l < lotes.Count && erro.Length == 0; l++)
                {
                    using var cmd = new SqlCommand(lotes[l], db, tx) { CommandTimeout = altera ? 300 : 120 };
                    cmd.StatementCompleted += (_, e) =>
                    {
                        contagens.Add(e.RecordCount);
                        mensagens.Add(e.RecordCount == 1 ? "(1 linha afetada)" : $"({e.RecordCount:N0} linhas afetadas)");
                    };
                    try
                    {
                        await using var r = await cmd.ExecuteReaderAsync(ct);
                        do
                        {
                            if (r.FieldCount == 0) continue;
                            var colunas = Enumerable.Range(0, r.FieldCount).Select(i => r.GetName(i) is { Length: > 0 } n ? n : "(Sem nome)").ToArray();
                            var linhas = new List<string?[]>(); bool cortada = false, abreviada = false;
                            while (await r.ReadAsync(ct))
                            {
                                if (linhas.Count >= LivreLinhasPorGrade || volume > LivreVolumeTotal) { cortada = true; continue; }
                                var v = new string?[r.FieldCount];
                                for (int i = 0; i < r.FieldCount; i++)
                                {
                                    var s = TextoLivre(r.GetValue(i));
                                    if (s != null && s.Length > LivreTextoMaximo) { s = s[..LivreTextoMaximo] + "…"; abreviada = true; }
                                    volume += (s?.Length ?? 4) + 8;
                                    v[i] = s;
                                }
                                linhas.Add(v);
                            }
                            linhasTotal += linhas.Count;
                            grades.Add(new GradeLivre(colunas, linhas, cortada, abreviada));
                        } while (await r.NextResultAsync(ct));
                    }
                    catch (SqlException e)
                    {
                        // 226/574/3902...: o comando não roda dentro de transação (CREATE DATABASE, ALTER DATABASE...)
                        if (previa && e.Errors.Cast<SqlError>().Any(x => x.Number is 226 or 574 or 3902 or 3903 or 3013))
                            semTransacao = true;
                        // Mostra o erro do SQL Server como no Management Studio
                        erro = string.Join("\n", e.Errors.Cast<SqlError>().Where(x => x.Class > 10)
                            .Select(x => $"Msg {x.Number}, Nível {x.Class}, Linha {x.LineNumber}{(lotes.Count > 1 ? $" (lote {l + 1})" : "")}: {x.Message}"));
                        if (erro.Length == 0) erro = e.Message;
                    }
                }
                if (tx != null)
                {
                    try { await tx.RollbackAsync(CancellationToken.None); } catch (InvalidOperationException) { } // o próprio SQL já desfez
                    if (somenteLeitura && !previa) mensagens.Add("Seu usuário só consulta: nada foi gravado.");
                }
            }
            finally
            {
                if (tx != null) await tx.DisposeAsync();
            }
            relogio.Stop();
            try { await FecharLog(log, id, erro.Length > 0 ? "Erro do SQL" : previa ? "Prévia desfeita" : altera ? "Confirmada" : "Concluída", linhasTotal); } catch (SqlException) { }

            if (previa)
            {
                if (semTransacao)
                    return new([], ["Prévia indisponível: o comando não pode rodar dentro de uma transação. Confira antes de executar."],
                        "", true, comandos, exclui, relogio.Elapsed, false);
                if (erro.Length > 0) // com erro não pede confirmação: mostra o erro (nada foi gravado)
                    return new(grades, mensagens.Prepend("Prévia: nada foi gravado.").ToList(), erro, false, comandos, exclui, relogio.Elapsed, false);
                // Linhas afetadas = contagens dos comandos menos as linhas devolvidas pelos SELECTs
                int afetadas = Math.Max(0, contagens.Sum() - grades.Sum(g => g.Linhas.Count));
                return new([], mensagens, "", true, comandos, exclui, relogio.Elapsed, false) { Afetadas = afetadas, PreviaFeita = true };
            }
            return new(grades, mensagens, erro, false, comandos, exclui, relogio.Elapsed, somenteLeitura);
        }
        finally { EmUso.TryRemove(a.Id, out _); }
    }

    private static string? TextoLivre(object v) => v switch
    {
        DBNull => null,
        DateTime d => d.TimeOfDay == TimeSpan.Zero ? d.ToString("yyyy-MM-dd") : d.ToString("yyyy-MM-dd HH:mm:ss.fff"),
        DateTimeOffset o => o.ToString("yyyy-MM-dd HH:mm:ss.fff zzz"),
        byte[] b => "0x" + Convert.ToHexString(b.Length > 2000 ? b[..2000] : b) + (b.Length > 2000 ? "…" : ""),
        bool x => x ? "1" : "0",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString()
    };

    // Excel de uma grade do SQL completo (números de verdade quando a coluna inteira é número sem zero à esquerda)
    internal async Task<byte[]> ExcelSqlLivre(Catalogo catalogo, GradeLivre grade, string texto, CancellationToken ct)
    {
        var a = catalogo.Destino;
        await AutorizarQuery(a.Empresa, a.Usuario, QueryComando.Acao.Consultar, catalogo.Ticket, a.Cliente, ct);
        await using var log = Abrir();
        long id = await IniciarLog(log, a, "SQL completo", QueryComando.Acao.Consultar, texto, "", false, ct, true);
        var bytes = PlanilhaGrade(grade, a, texto);
        await FecharLog(log, id, "Excel gerado", grade.Linhas.Count);
        return bytes;
    }

    private static readonly Regex NumeroExcel = new(@"^-?(0|[1-9][0-9]{0,14})(\.[0-9]+)?$", RegexOptions.CultureInvariant);

    private static byte[] PlanilhaGrade(GradeLivre g, DestinoQuery a, string texto)
    {
        const string Ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        int n = g.Colunas.Length;
        var numero = Enumerable.Range(0, n).Select(i => g.Linhas.Any(l => l[i] != null) && g.Linhas.All(l => l[i] == null || NumeroExcel.IsMatch(l[i]!))).ToArray();
        static string Limpo(string v) => string.Concat(v.EnumerateRunes().Where(x => x.Value > 65535 || XmlConvert.IsXmlChar((char)x.Value)));
        static string Coluna(int c) { string s = ""; for (; c > 0; c = (c - 1) / 26) s = (char)('A' + (c - 1) % 26) + s; return s; }
        using var saida = new MemoryStream();
        using (var zip = new ZipArchive(saida, ZipArchiveMode.Create, true))
        {
            void Parte(string nome, string conteudo) { using var w = new StreamWriter(zip.CreateEntry(nome, CompressionLevel.Fastest).Open(), new UTF8Encoding(false)); w.Write(conteudo); }
            Parte("[Content_Types].xml", """<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/><Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/><Override PartName="/xl/worksheets/sheet2.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/><Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/></Types>""");
            Parte("_rels/.rels", """<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/></Relationships>""");
            Parte("xl/workbook.xml", """<workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="Resultado" sheetId="1" r:id="rId1"/><sheet name="Consulta" sheetId="2" r:id="rId2"/></sheets></workbook>""");
            Parte("xl/_rels/workbook.xml.rels", """<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/><Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet2.xml"/><Relationship Id="rId3" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/></Relationships>""");
            Parte("xl/styles.xml", """<styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><fonts count="2"><font><sz val="11"/><name val="Calibri"/></font><font><b/><color rgb="FFFFFFFF"/><sz val="11"/><name val="Calibri"/></font></fonts><fills count="3"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill><fill><patternFill patternType="solid"><fgColor rgb="FF156494"/><bgColor indexed="64"/></patternFill></fill></fills><borders count="1"><border/></borders><cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs><cellXfs count="2"><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/><xf numFmtId="0" fontId="1" fillId="2" borderId="0" xfId="0" applyFill="1" applyFont="1"/></cellXfs><cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles></styleSheet>""");

            void Planilha(string nome, IReadOnlyList<string[]> cab, IEnumerable<string?[]> linhas, bool[]? num, int[] larguras)
            {
                using var x = XmlWriter.Create(zip.CreateEntry(nome, CompressionLevel.Fastest).Open(), new XmlWriterSettings { Encoding = new UTF8Encoding(false) });
                x.WriteStartElement("worksheet", Ns);
                x.WriteStartElement("sheetViews", Ns); x.WriteStartElement("sheetView", Ns); x.WriteAttributeString("workbookViewId", "0");
                x.WriteStartElement("pane", Ns); x.WriteAttributeString("ySplit", "1"); x.WriteAttributeString("topLeftCell", "A2"); x.WriteAttributeString("state", "frozen");
                x.WriteEndElement(); x.WriteEndElement(); x.WriteEndElement();
                x.WriteStartElement("cols", Ns);
                for (int i = 0; i < larguras.Length; i++)
                {
                    x.WriteStartElement("col", Ns); x.WriteAttributeString("min", (i + 1).ToString()); x.WriteAttributeString("max", (i + 1).ToString());
                    x.WriteAttributeString("width", larguras[i].ToString()); x.WriteAttributeString("customWidth", "1"); x.WriteEndElement();
                }
                x.WriteEndElement();
                x.WriteStartElement("sheetData", Ns);
                int r = 0;
                void Linha(string?[] valores, bool cabecalho)
                {
                    r++;
                    x.WriteStartElement("row", Ns); x.WriteAttributeString("r", r.ToString());
                    for (int i = 0; i < valores.Length; i++)
                    {
                        if (valores[i] == null) continue;
                        x.WriteStartElement("c", Ns); x.WriteAttributeString("r", Coluna(i + 1) + r);
                        if (cabecalho) x.WriteAttributeString("s", "1");
                        if (!cabecalho && num != null && num[i]) x.WriteElementString("v", Ns, valores[i]);
                        else
                        {
                            x.WriteAttributeString("t", "inlineStr"); x.WriteStartElement("is", Ns); x.WriteStartElement("t", Ns);
                            x.WriteAttributeString("xml", "space", "http://www.w3.org/XML/1998/namespace", "preserve");
                            x.WriteString(Limpo(valores[i]!)); x.WriteEndElement(); x.WriteEndElement();
                        }
                        x.WriteEndElement();
                    }
                    x.WriteEndElement();
                }
                foreach (var c in cab) Linha(c, true);
                foreach (var l in linhas) Linha(l, false);
                x.WriteEndElement(); x.WriteEndElement();
            }
            var larg = Enumerable.Range(0, n).Select(i => Math.Clamp(Math.Max(g.Colunas[i].Length, g.Linhas.Take(500).Select(l => l[i]?.Length ?? 0).DefaultIfEmpty(0).Max()) + 2, 8, 60)).ToArray();
            Planilha("xl/worksheets/sheet1.xml", [g.Colunas], g.Linhas, numero, larg);
            string[][] info =
            [
                ["Código do cliente", a.Cliente.ToString()], ["Banco", a.Banco], ["Gerado em", DateTime.Now.ToString("dd/MM/yyyy HH:mm")],
                ["Gerado por", a.Usuario], ["Linhas", g.Linhas.Count.ToString("N0", new CultureInfo("pt-BR")) + (g.Cortada ? " (resultado cortado)" : "")],
                ["Comando", texto.Length > 30000 ? texto[..30000] + "…" : texto],
            ];
            Planilha("xl/worksheets/sheet2.xml", [["Informação", "Valor"]], info, null, [20, 100]);
        }
        return saida.ToArray();
    }
}
