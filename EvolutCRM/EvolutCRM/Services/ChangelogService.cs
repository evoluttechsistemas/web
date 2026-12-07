using Microsoft.Data.SqlClient;
using EvolutCRM.Models;

namespace EvolutCRM.Services
{
    /// <summary>
    /// Novidades do sistema ("o que foi atualizado"): ParametrosHelp (Tipo = 'CHANGELOG') + ParametrosHelpLido.
    /// ParametrosHelpLido NÃO tem CodEmp: quem viu é identificado pelo código da novidade + usuário
    /// (a novidade já é de uma empresa). Filtrar CodEmp nela quebrava a consulta inteira.
    ///
    /// Situação (coluna Ativo):
    ///   P = aguardando a próxima atualização do HELP (é assim que toda novidade nasce)
    ///   S = liberada (mostrada para os usuários)
    ///   N = oculta
    /// Quando o HELP sobe com uma versão nova (publicação), as pendentes passam para S de uma vez
    /// (ver LiberarNaAtualizacaoAsync, chamado no Program.cs). DataHora passa a ser a hora da liberação.
    /// </summary>
    public class ChangelogService
    {
        private readonly string _conn;
        private readonly UserState? _userState;

        /// <summary>Só mostra para o usuário novidades destes últimos dias (usuário novo não recebe o histórico inteiro).</summary>
        public const int DiasNovidade = 60;

        public ChangelogService(string connectionString)
        {
            _conn = connectionString;
        }

        public ChangelogService(string connectionString, UserState userState)
        {
            _conn = connectionString;
            _userState = userState;
        }

        private int CodEmpAtual =>
            _userState is not null && _userState.CurrentCompanyId > 0 ? _userState.CurrentCompanyId : 2;

        private void AddCodEmp(SqlCommand cmd)
        {
            if (!cmd.Parameters.Contains("@CodEmp"))
                cmd.Parameters.AddWithValue("@CodEmp", CodEmpAtual);
        }

        // ───────────────────────── para o usuário ─────────────────────────

        public async Task<List<ChangelogVersao>> ObterChangelogNaoLidoAsync(string usuario, string sistema)
        {
            var itens = new List<ChangelogItem>();

            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();

            // Não mostra:
            //  - o que o usuário já marcou "Entendi";
            //  - o que já foi mostrado a ele antes da última liberação (clicou "Ver depois" e depois
            //    saiu outra atualização: o que já foi mostrado não volta).
            using var cmd = new SqlCommand($@"
                DECLARE @UltimaLiberacao DATETIME =
                    (SELECT MAX(DataHora) FROM ParametrosHelp
                      WHERE CodEmp = @CodEmp AND Tipo = 'CHANGELOG' AND Ativo = 'S');

                SELECT
                    P.Codigo,
                    ISNULL(P.Titulo, '')                AS Titulo,
                    ISNULL(P.Descricao, '')             AS Descricao,
                    ISNULL(P.Icone, 'ti-news')          AS Icone,
                    ISNULL(P.TipoAlteracao,'MELHORIA')  AS TipoAlteracao,
                    ISNULL(P.Versao, '')                AS Versao,
                    ISNULL(P.Destaque, 'N')             AS Destaque,
                    P.DataHora,
                    ISNULL(P.Referencia, '')            AS Referencia
                FROM ParametrosHelp P
                WHERE P.CodEmp = @CodEmp
                  AND P.Tipo  = 'CHANGELOG'
                  AND P.Ativo = 'S'
                  AND (P.Sistema = @Sistema OR P.Sistema = 'AMBOS')
                  AND P.DataHora >= DATEADD(DAY, -{DiasNovidade}, GETDATE())
                  AND NOT EXISTS (
                        SELECT 1
                        FROM ParametrosHelpLido L
                        WHERE L.CodParametrosHelp = P.Codigo
                          AND UPPER(L.Usuario) = UPPER(@Usuario)
                          AND (L.NaoMostrarMais = 'S' OR L.DataHoraLido < @UltimaLiberacao))
                ORDER BY P.DataHora DESC, P.Codigo DESC", conn);

            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@Usuario", usuario.Trim());
            cmd.Parameters.AddWithValue("@Sistema", sistema);

            using var rd = await cmd.ExecuteReaderAsync();
            while (await rd.ReadAsync())
            {
                itens.Add(new ChangelogItem
                {
                    Codigo = rd.GetInt32(0),
                    Titulo = rd.GetString(1),
                    Descricao = rd.GetString(2),
                    Icone = rd.GetString(3),
                    TipoAlteracao = rd.GetString(4),
                    Versao = rd.GetString(5),
                    Destaque = rd.GetString(6) == "S",
                    DataHora = rd.GetDateTime(7),
                    Referencia = rd.GetString(8)
                });
            }

            // Versão mais nova primeiro (pela data, não pelo texto da versão)
            return itens
                .GroupBy(i => i.Versao)
                .OrderByDescending(g => g.Max(i => i.DataHora))
                .Select(g => new ChangelogVersao
                {
                    Versao = g.Key,
                    Sistema = sistema,
                    Itens = g.OrderByDescending(i => i.Destaque).ThenByDescending(i => i.DataHora).ToList()
                })
                .ToList();
        }

        public Task MarcarVerDepoisAsync(string usuario, List<int> codigos) => MarcarAsync(usuario, codigos, false);

        public Task MarcarNaoMostrarMaisAsync(string usuario, List<int> codigos) => MarcarAsync(usuario, codigos, true);

        private async Task MarcarAsync(string usuario, List<int> codigos, bool naoMostrarMais)
        {
            if (codigos.Count == 0 || string.IsNullOrWhiteSpace(usuario)) return;

            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();

            foreach (var cod in codigos.Distinct())
            {
                using var cmd = new SqlCommand(@"
                    IF EXISTS (SELECT 1 FROM ParametrosHelpLido
                               WHERE CodParametrosHelp = @Cod AND UPPER(Usuario) = UPPER(@Usuario))
                    BEGIN
                        IF @NaoMostrar = 'S'
                            UPDATE ParametrosHelpLido
                               SET NaoMostrarMais = 'S', DataHoraLido = GETDATE()
                             WHERE CodParametrosHelp = @Cod AND UPPER(Usuario) = UPPER(@Usuario);
                    END
                    ELSE
                        INSERT INTO ParametrosHelpLido (CodParametrosHelp, Usuario, NaoMostrarMais, DataHoraLido)
                        VALUES (@Cod, @Usuario, @NaoMostrar, GETDATE());", conn);

                cmd.Parameters.AddWithValue("@Cod", cod);
                cmd.Parameters.AddWithValue("@Usuario", usuario.Trim());
                cmd.Parameters.AddWithValue("@NaoMostrar", naoMostrarMais ? "S" : "N");
                await cmd.ExecuteNonQueryAsync();
            }
        }

        // ───────────────────────── tela de administração ─────────────────────────

        public async Task<List<ChangelogItemAdminDto>> ListarAdminAsync()
        {
            var lista = new List<ChangelogItemAdminDto>();
            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();

            using var cmd = new SqlCommand(@"
                SELECT P.Codigo, ISNULL(P.Titulo,'') AS Titulo, ISNULL(P.Descricao,'') AS Descricao,
                       ISNULL(P.Versao,'') AS Versao, ISNULL(P.Sistema,'HELP') AS Sistema,
                       ISNULL(P.TipoAlteracao,'MELHORIA') AS TipoAlteracao,
                       ISNULL(P.Icone,'ti-news') AS Icone,
                       ISNULL(P.Referencia,'') AS Referencia,
                       ISNULL(P.Destaque,'N') AS Destaque, P.DataHora, ISNULL(P.Ativo,'N') AS Ativo,
                       (SELECT COUNT(DISTINCT UPPER(L.Usuario)) FROM ParametrosHelpLido L
                         WHERE L.CodParametrosHelp = P.Codigo AND L.NaoMostrarMais = 'S') AS Vistos
                FROM ParametrosHelp P
                WHERE P.CodEmp = @CodEmp
                  AND P.Tipo = 'CHANGELOG'
                ORDER BY P.DataHora DESC", conn);

            AddCodEmp(cmd);

            using var rd = await cmd.ExecuteReaderAsync();
            while (await rd.ReadAsync())
                lista.Add(new ChangelogItemAdminDto
                {
                    Codigo = rd.GetInt32(0),
                    Titulo = rd.GetString(1),
                    Descricao = rd.GetString(2),
                    Versao = rd.GetString(3),
                    Sistema = rd.GetString(4),
                    TipoAlteracao = rd.GetString(5),
                    Icone = rd.GetString(6),
                    Referencia = rd.GetString(7),
                    Destaque = rd.GetString(8) == "S",
                    DataHora = rd.GetDateTime(9),
                    Ativo = rd.GetString(10) == "S",
                    Situacao = rd.GetString(10),
                    Vistos = rd.GetInt32(11)
                });

            return lista;
        }

        /// <summary>Usuários ativos do HELP na empresa (para mostrar "vistos por X de Y").</summary>
        public async Task<int> ContarUsuariosAtivosAsync()
        {
            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();
            using var cmd = new SqlCommand(@"
                SELECT COUNT(DISTINCT UPPER(Usuario)) FROM Usuario
                WHERE CodEmp = @CodEmp AND ISNULL(Inativo,'N') = 'N' AND ISNULL(Help,'N') = 'S'", conn);
            AddCodEmp(cmd);
            return Convert.ToInt32(await cmd.ExecuteScalarAsync() ?? 0);
        }

        public async Task InserirAsync(ParametrosHelpAdminModel m)
        {
            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();
            await InserirAsync(conn, m);
        }

        /// <summary>Várias novidades de uma vez (cadastro em lote).</summary>
        public async Task<int> InserirVariosAsync(IEnumerable<ParametrosHelpAdminModel> itens)
        {
            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();
            var n = 0;
            foreach (var m in itens)
            {
                await InserirAsync(conn, m);
                n++;
            }
            return n;
        }

        private async Task InserirAsync(SqlConnection conn, ParametrosHelpAdminModel m)
        {
            using var cmd = new SqlCommand(@"
                INSERT INTO ParametrosHelp
                    (CodEmp, Tipo, Sistema, Versao, Titulo, Descricao, Icone, TipoAlteracao,
                     Usuario, DataHora, Ativo, Destaque, Referencia)
                VALUES
                    (@CodEmp, 'CHANGELOG', @Sistema, @Versao, @Titulo, @Descricao, @Icone,
                     @TipoAlteracao, @Usuario, GETDATE(), 'P', @Destaque, @Referencia)", conn);

            AddCodEmp(cmd);
            Preencher(cmd, m);
            cmd.Parameters.AddWithValue("@Usuario", (object?)_userState?.CurrentUser ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task AtualizarAsync(ParametrosHelpAdminModel m)
        {
            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();

            using var cmd = new SqlCommand(@"
                UPDATE ParametrosHelp SET
                    Sistema       = @Sistema,
                    Versao        = @Versao,
                    Titulo        = @Titulo,
                    Descricao     = @Descricao,
                    Icone         = @Icone,
                    TipoAlteracao = @TipoAlteracao,
                    Destaque      = @Destaque,
                    Referencia    = @Referencia
                WHERE Codigo = @Codigo
                  AND CodEmp = @CodEmp
                  AND Tipo = 'CHANGELOG'", conn);

            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@Codigo", m.Codigo);
            Preencher(cmd, m);
            await cmd.ExecuteNonQueryAsync();
        }

        /// <summary>Ocultar (N) ou voltar a aguardar a próxima atualização (P). Quem já viu continua sem ver de novo.</summary>
        public async Task DefinirSituacaoAsync(int codigo, bool ocultar)
        {
            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();
            using var cmd = new SqlCommand(@"
                UPDATE ParametrosHelp SET Ativo = @Ativo
                WHERE Codigo = @Codigo AND CodEmp = @CodEmp AND Tipo = 'CHANGELOG'", conn);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@Codigo", codigo);
            cmd.Parameters.AddWithValue("@Ativo", ocultar ? "N" : "P");
            await cmd.ExecuteNonQueryAsync();
        }

        /// <summary>
        /// Libera agora, sem esperar a atualização (uma novidade, ou todas as pendentes se codigo = null).
        /// Só mexe nas que estão aguardando (P).
        /// </summary>
        public async Task<int> LiberarAgoraAsync(int? codigo = null)
        {
            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();
            using var cmd = new SqlCommand(@"
                UPDATE ParametrosHelp SET Ativo = 'S', DataHora = GETDATE()
                WHERE CodEmp = @CodEmp AND Tipo = 'CHANGELOG' AND Ativo = 'P'
                  AND (@Codigo IS NULL OR Codigo = @Codigo)", conn);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@Codigo", (object?)codigo ?? DBNull.Value);
            return await cmd.ExecuteNonQueryAsync();
        }

        /// <summary>
        /// Chamado quando o HELP inicia. Se esta é uma versão nova do HELP (publicação), libera todas as
        /// novidades pendentes. Reiniciar o site ou reciclar o IIS com a mesma versão não libera nada.
        /// Retorna quantas foram liberadas.
        /// </summary>
        public static async Task<int> LiberarNaAtualizacaoAsync(string connectionString)
        {
            var asm = typeof(ChangelogService).Assembly;
            var dataDll = string.IsNullOrEmpty(asm.Location) ? "" : File.GetLastWriteTimeUtc(asm.Location).ToString("yyyyMMddHHmmss");
            var marca = $"{asm.ManifestModule.ModuleVersionId:N}|{dataDll}";

            using var conn = new SqlConnection(connectionString);
            await conn.OpenAsync();
            using var cmd = new SqlCommand(@"
                SET XACT_ABORT ON;
                BEGIN TRAN;
                DECLARE @Atual NVARCHAR(MAX) =
                    (SELECT TOP 1 Detalhe FROM ParametrosHelp WITH (UPDLOCK, HOLDLOCK)
                      WHERE Tipo = 'CHANGELOG_BUILD' ORDER BY Codigo);
                DECLARE @Liberadas INT = 0;

                IF @Atual IS NULL OR @Atual <> @Marca
                BEGIN
                    UPDATE ParametrosHelp SET Ativo = 'S', DataHora = GETDATE()
                     WHERE Tipo = 'CHANGELOG' AND Ativo = 'P';
                    SET @Liberadas = @@ROWCOUNT;

                    IF @Atual IS NULL
                        INSERT INTO ParametrosHelp (CodEmp, Tipo, Sistema, Versao, Titulo, Detalhe, DataHora, Ativo, Destaque)
                        VALUES (0, 'CHANGELOG_BUILD', 'HELP', '', N'Última versão do HELP publicada (controle das novidades)', @Marca, GETDATE(), 'N', 'N');
                    ELSE
                        UPDATE ParametrosHelp SET Detalhe = @Marca, DataHora = GETDATE()
                         WHERE Tipo = 'CHANGELOG_BUILD';
                END

                COMMIT;
                SELECT @Liberadas;", conn);
            cmd.Parameters.AddWithValue("@Marca", marca);
            return Convert.ToInt32(await cmd.ExecuteScalarAsync() ?? 0);
        }

        public async Task ExcluirItemAsync(int codigo)
        {
            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();

            // Só apaga as leituras se a novidade for desta empresa (a tabela de leitura não tem CodEmp)
            using var cmd = new SqlCommand(@"
                IF EXISTS (SELECT 1 FROM ParametrosHelp WHERE Codigo = @Codigo AND CodEmp = @CodEmp AND Tipo = 'CHANGELOG')
                BEGIN
                    DELETE FROM ParametrosHelpLido WHERE CodParametrosHelp = @Codigo;
                    DELETE FROM ParametrosHelp WHERE Codigo = @Codigo AND CodEmp = @CodEmp AND Tipo = 'CHANGELOG';
                END", conn);

            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@Codigo", codigo);
            await cmd.ExecuteNonQueryAsync();
        }

        private static void Preencher(SqlCommand cmd, ParametrosHelpAdminModel m)
        {
            cmd.Parameters.AddWithValue("@Sistema", string.IsNullOrWhiteSpace(m.Sistema) ? "HELP" : m.Sistema);
            cmd.Parameters.AddWithValue("@Versao", (m.Versao ?? "").Trim());
            cmd.Parameters.AddWithValue("@Titulo", (m.Titulo ?? "").Trim());
            cmd.Parameters.AddWithValue("@Descricao", (m.Descricao ?? "").Trim());
            cmd.Parameters.AddWithValue("@Icone", string.IsNullOrWhiteSpace(m.Icone) ? "ti-sparkles" : m.Icone.Trim());
            cmd.Parameters.AddWithValue("@TipoAlteracao", string.IsNullOrWhiteSpace(m.TipoAlteracao) ? "MELHORIA" : m.TipoAlteracao);
            cmd.Parameters.AddWithValue("@Destaque", m.Destaque ? "S" : "N");
            cmd.Parameters.AddWithValue("@Referencia", string.IsNullOrWhiteSpace(m.Referencia) ? DBNull.Value : m.Referencia.Trim());
        }
    }
}
