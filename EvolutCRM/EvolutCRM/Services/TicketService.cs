using EvolutCRM.Models;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Data.SqlClient;
using System.Data;
using System.Data.Common;
using EvolutCRM.Helpers;


namespace EvolutCRM.Services
{
    using System.Runtime.InteropServices;
    using System.Text;

    public class KHelpResult
    {
        public bool Success { get; set; }
        public int Code { get; set; }
        public string ErrorMessage { get; set; } = "";
        public string Data { get; set; } = "";
    }

    public static class KHelpDeskIntegraNative
    {
        private const string DllName = "KHelpDeskIntegraV3.dll";

        [DllImport(DllName, CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Ansi)]
        private static extern int KHelp_Connect(
            string ip,
            int port,
            string privateKey,
            string id,
            string password,
            byte[] result,
            ref int resultSize
        );

        [DllImport(DllName, CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Ansi)]
        private static extern int KHelp_GetLastErrorText(
            byte[] result,
            ref int resultSize
        );

        public static KHelpResult Connect(
            string ip,
            int port,
            string privateKey,
            string id,
            string password
        )
        {
            var buffer = new byte[8192];
            var size = buffer.Length;

            var code = KHelp_Connect(
                ip,
                port,
                privateKey,
                id,
                password,
                buffer,
                ref size
            );

            var data = Encoding.Default.GetString(buffer, 0, Math.Max(0, Math.Min(size, buffer.Length)))
                .TrimEnd('\0');

            var result = new KHelpResult
            {
                Code = code,
                Success = code == 0,
                Data = data
            };

            if (!result.Success)
                result.ErrorMessage = GetLastErrorText();

            return result;
        }

        private static string GetLastErrorText()
        {
            var buffer = new byte[4096];
            var size = buffer.Length;

            var code = KHelp_GetLastErrorText(
                buffer,
                ref size
            );

            if (code != 0)
                return "";

            return Encoding.Default.GetString(buffer, 0, Math.Max(0, Math.Min(size, buffer.Length)))
                .TrimEnd('\0');
        }
    }


    /// <summary>Resultado do "Criar Card no CRM" do ticket.</summary>
    public sealed record CardDoTicketResultado(int CodCard, bool Reaproveitado, string Funil);

    public class TicketService
    {
        private readonly string _conn;
        private readonly UserState _state;
        private readonly OpenAiClient _openAi;

        // Última análise de assunto/sentimento por ticket (evita chamar a IA a cada mensagem do cliente)
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, DateTime> _ultimaAnaliseContexto = new();
        private readonly HealthMonitorService _monitor;  // ← ADD
        private readonly ResumoTransferenciaService _resumoTransf;   // resumo para quem recebe o ticket transferido

        public TicketService(IConfiguration cfg, UserState state, OpenAiClient openAi, HealthMonitorService monitor,
            ResumoTransferenciaService resumoTransf)
        {
            _conn = cfg.GetConnectionString("Connection");
            _state = state;
            _openAi = openAi;
            _monitor = monitor;  // ← ADD
            _resumoTransf = resumoTransf;
        }

        /// <summary>Responsável atual do ticket (antes de salvar), para saber se houve transferência.</summary>
        private async Task<string> ResponsavelAtualAsync(SqlConnection conn, int ticket)
        {
            using var cmd = new SqlCommand("SELECT ISNULL(Usuario, '') FROM TicketChamadoC WHERE Codigo = @id AND CodEmp = @CodEmp", conn);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@id", ticket);
            return ((await cmd.ExecuteScalarAsync())?.ToString() ?? "").Trim();
        }

        private int CodEmpAtual
        {
            get
            {
                if (_state.CurrentCompanyId <= 0)
                    throw new InvalidOperationException("Empresa do usuário não carregada no UserState.");

                return _state.CurrentCompanyId;
            }
        }

        private void AddCodEmp(SqlCommand cmd)
        {
            if (!cmd.Parameters.Contains("@CodEmp"))
                cmd.Parameters.AddWithValue("@CodEmp", CodEmpAtual);
        }

        private static void AddCodEmp(SqlCommand cmd, int codEmp)
        {
            if (!cmd.Parameters.Contains("@CodEmp"))
                cmd.Parameters.AddWithValue("@CodEmp", codEmp);
        }

        private async Task<int> ObterCodEmpPorInstanciaAsync(SqlConnection con, int codInstancia, int codEmpInformado = 0)
        {
            if (codEmpInformado > 0)
                return codEmpInformado;

            if (codInstancia <= 0)
                return 2;

            using var cmd = new SqlCommand(@"
SELECT TOP 1 CodEmp
FROM WhatsAppInstancia
WHERE Codigo = @CodInstancia", con);

            cmd.Parameters.AddWithValue("@CodInstancia", codInstancia);

            var result = await cmd.ExecuteScalarAsync();
            var codEmp = result == null || result == DBNull.Value ? 0 : Convert.ToInt32(result);

            if (codEmp <= 0)
                return 2;

            return codEmp;
        }

        /// <summary>
        /// "Impressão digital" leve da lista de tickets abertos (sem ler mensagens nem textos longos).
        /// A tela Tickets consulta isto a cada 5s e só recarrega a lista inteira quando muda.
        /// </summary>
        public async Task<string> AssinaturaListaChamadosAsync()
        {
            using var con = new SqlConnection(_conn);
            await con.OpenAsync();

            const string sql = @"
SELECT CONCAT(
    COUNT(*), ':',
    ISNULL(CHECKSUM_AGG(CHECKSUM(Codigo, Usuario, Novo, CodSituacao, Prioridade, CodTipo, CodSetor,
                                 CodCliente, Assunto, UsuarioAbertura, DataHoraUltimaGravacao, UsuarioUltimaGravacao)), 0), ':',
    (SELECT ISNULL(MAX(Codigo), 0) FROM TicketChamadoD))
FROM TicketChamadoC
WHERE CodEmp = @CodEmp
  AND ISNULL(CodSituacao, 1) <> 3
  AND ISNULL(ChatInterno, 'N') <> 'S'";

            using var cmd = new SqlCommand(sql, con);
            AddCodEmp(cmd);
            return Convert.ToString(await cmd.ExecuteScalarAsync()) ?? "";
        }

        public async Task<List<TicketChamadoCModel>> ListarChamadosAsync()
        {
            var lista = new List<TicketChamadoCModel>();

            using var con = new SqlConnection(_conn);
            await con.OpenAsync();

            var sql = @"
    SELECT 
    T.Codigo,
    ISNULL(T.CodSetor, 1) AS CodSetor,
    ISNULL(T.CodCliente, 0) AS CodCliente,
    C.Nome AS NomeCliente,
    C.Apelido AS ApelidoCliente,
    ISNULL(T.Assunto, '') AS Assunto,
    T.Usuario,
    T.UsuarioAbertura,
    ISNULL(T.CodSituacao, 1) AS CodSituacao,
    ISNULL(T.DataHoraAbertura, GETDATE()) AS DataHoraAbertura,
    ISNULL(T.DataHoraUltimaGravacao, T.DataHoraAbertura) AS DataHoraUltimaGravacao,
    ISNULL(T.Novo, 'N') AS Novo,
    ISNULL(T.CodTipo, 1) AS CodTipo,
    ISNULL(T.Prioridade, 2) AS Prioridade,
    ISNULL(T.UsuarioUltimaGravacao, '') AS UsuarioUltimaGravacao,
    AP.StatusAprovacao,
    F.FotoUrl AS FotoClienteUrl
FROM TicketChamadoC T
LEFT JOIN Cliente C ON C.Codigo = T.CodCliente AND C.CodEmp = T.CodEmp
LEFT JOIN ClienteWhatsAppFoto F
       ON F.CodEmp = T.CodEmp
      AND F.Telefone = REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(ISNULL(T.TelefoneWhatsApp, ''), '+', ''), ' ', ''), '-', ''), '(', ''), ')', ''), '.', '')
OUTER APPLY (
    SELECT TOP 1
        CASE
            WHEN D.Anotacao LIKE N'✅ Ticket aprovado%' THEN 'APROVADO'
            WHEN D.Anotacao LIKE N'❌ Ticket recusado%' THEN 'RECUSADO'
            ELSE NULL
        END AS StatusAprovacao
    FROM TicketChamadoD D
    WHERE D.CodTicketChamadoC = T.Codigo
      AND D.CodEmp = T.CodEmp
      AND (
          D.Anotacao LIKE N'✅ Ticket aprovado%'
          OR D.Anotacao LIKE N'❌ Ticket recusado%'
      )
    ORDER BY D.DataHora DESC, D.Codigo DESC
) AP
WHERE T.CodEmp = @CodEmp
  AND ISNULL(T.CodSituacao, 1) <> 3
  AND ISNULL(T.ChatInterno, 'N') <> 'S'
ORDER BY 
    CASE WHEN ISNULL(T.Novo, 'N') = 'S' THEN 0 ELSE 1 END,
    ISNULL(T.DataHoraUltimaGravacao, T.DataHoraAbertura) DESC";

            using var cmd = new SqlCommand(sql, con);
            AddCodEmp(cmd);
            using var rd = await cmd.ExecuteReaderAsync();

            while (await rd.ReadAsync())
            {
                lista.Add(new TicketChamadoCModel
                {
                    Codigo = rd.IsDBNull(0) ? 0 : rd.GetInt32(0),
                    CodSetor = rd.IsDBNull(1) ? 1 : rd.GetInt32(1),
                    CodCliente = rd.IsDBNull(2) ? 0 : rd.GetInt32(2),
                    NomeCliente = rd.IsDBNull(3) ? null : rd.GetString(3),
                    ApelidoCliente = rd.IsDBNull(4) ? null : rd.GetString(4),
                    Assunto = rd.IsDBNull(5) ? "" : rd.GetString(5),
                    Usuario = rd.IsDBNull(6) ? null : rd.GetString(6),
                    UsuarioAbertura = rd.IsDBNull(7) ? null : rd.GetString(7),
                    CodSituacao = rd.IsDBNull(8) ? 1 : rd.GetInt32(8),
                    DataHoraAbertura = rd.IsDBNull(9) ? DateTime.Now : rd.GetDateTime(9),
                    DataHoraUltimaGravacao = rd.IsDBNull(10)
        ? (rd.IsDBNull(9) ? DateTime.Now : rd.GetDateTime(9))
        : rd.GetDateTime(10),
                    Novo = rd.IsDBNull(11) ? "N" : rd.GetString(11),
                    CodTipo = rd.IsDBNull(12) ? 1 : rd.GetInt32(12),
                    Prioridade = rd.IsDBNull(13) ? 2 : rd.GetInt32(13),
                    UsuarioUltimaGravacao = rd.IsDBNull(14) ? "" : rd.GetString(14),
                    StatusAprovacao = rd.IsDBNull(15) ? null : rd.GetString(15),
                    FotoClienteUrl = rd.IsDBNull(16) ? null : rd.GetString(16)
                });
            }

            return lista;
        }

        /// <summary>
        /// Versão leve da ListarChamadosAsync para os avisos do MainLayout (a cada 5s):
        /// só traz os tickets que podem gerar aviso (novos ou aguardando resposta do atendente)
        /// e sem as colunas que só a tela de Tickets usa (aprovação e foto do cliente).
        /// </summary>
        // Desempenho: a lista de notificação é igual para todos os usuários da empresa.
        // Antes cada pessoa logada rodava esta consulta pesada a cada 5 s; agora roda no máximo
        // uma vez a cada 4 s por empresa e todos recebem uma cópia.
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, (DateTime Quando, Task<List<TicketChamadoCModel>> Tarefa)> _cacheNotificacao = new();
        private static readonly Func<object, object> _clonar =
            (Func<object, object>)Delegate.CreateDelegate(typeof(Func<object, object>),
                typeof(object).GetMethod("MemberwiseClone", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!);

        public async Task<List<TicketChamadoCModel>> ListarChamadosParaNotificacaoAsync()
        {
            var emp = CodEmpAtual;
            var agora = DateTime.UtcNow;
            if (!_cacheNotificacao.TryGetValue(emp, out var item) || agora - item.Quando > TimeSpan.FromSeconds(4) || item.Tarefa.IsFaulted || item.Tarefa.IsCanceled)
            {
                var nova = (agora, ConsultarChamadosParaNotificacaoAsync(emp));
                item = _cacheNotificacao.AddOrUpdate(emp, nova, (_, velho) =>
                    agora - velho.Quando > TimeSpan.FromSeconds(4) || velho.Tarefa.IsFaulted || velho.Tarefa.IsCanceled ? nova : velho);
            }
            var compartilhada = await item.Tarefa;
            // cópia para cada tela (quem mexer num item não altera a lista dos outros)
            return compartilhada.Select(t => (TicketChamadoCModel)_clonar(t)).ToList();
        }

        private async Task<List<TicketChamadoCModel>> ConsultarChamadosParaNotificacaoAsync(int codEmp)
        {
            var lista = new List<TicketChamadoCModel>();

            using var con = new SqlConnection(_conn);
            await con.OpenAsync();

            const string sql = @"
SELECT
    T.Codigo,
    ISNULL(T.CodSetor, 1) AS CodSetor,
    ISNULL(T.CodCliente, 0) AS CodCliente,
    C.Nome AS NomeCliente,
    C.Apelido AS ApelidoCliente,
    ISNULL(T.Assunto, '') AS Assunto,
    T.Usuario,
    T.UsuarioAbertura,
    ISNULL(T.CodSituacao, 1) AS CodSituacao,
    ISNULL(T.DataHoraAbertura, GETDATE()) AS DataHoraAbertura,
    ISNULL(T.DataHoraUltimaGravacao, T.DataHoraAbertura) AS DataHoraUltimaGravacao,
    ISNULL(T.Novo, 'N') AS Novo,
    ISNULL(T.CodTipo, 1) AS CodTipo,
    ISNULL(T.Prioridade, 2) AS Prioridade,
    ISNULL(T.UsuarioUltimaGravacao, '') AS UsuarioUltimaGravacao,
    -- responsável offline ou em status que não conta como disponível (almoço etc.)
    CASE WHEN EXISTS (SELECT 1 FROM Usuario RU
                      LEFT JOIN UsuarioStatus RS ON RS.CodEmp = RU.CodEmp AND RS.Codigo = RU.CodUsuarioStatus
                      WHERE RU.CodEmp = T.CodEmp
                        AND UPPER(LTRIM(RTRIM(RU.Usuario))) = UPPER(LTRIM(RTRIM(ISNULL(T.Usuario, ''))))
                        AND (ISNULL(RU.Online, 'N') <> 'S'
                             OR (RU.CodUsuarioStatus IS NOT NULL AND ISNULL(RS.Disponivel, 'S') = 'N')))
         THEN 1 ELSE 0 END AS ResponsavelIndisponivel,
    -- Sem atendimento pelas MENSAGENS, não pelo cabeçalho: o cabeçalho fica com WHATSAPP a cada
    -- mensagem do cliente, mesmo com o atendente conversando. Aqui: desde quando o cliente espera
    -- (1ª mensagem dele depois da última resposta de um atendente); NULL = já respondido.
    E.AguardandoDesde
FROM TicketChamadoC T
LEFT JOIN Cliente C ON C.Codigo = T.CodCliente AND C.CodEmp = T.CodEmp
OUTER APPLY (
    SELECT MAX(D.DataHora) AS UltimaResposta
    FROM TicketChamadoD D
    WHERE D.CodEmp = T.CodEmp AND D.CodTicketChamadoC = T.Codigo
      AND ISNULL(D.EnvioCliente, 'N') = 'N'
      AND ISNULL(D.MensagemExcluida, 'N') = 'N'
      AND ISNULL(D.StatusWhatsApp, '') NOT IN ('ia_processing', 'saudacao_auto', 'aguarde_auto')
      AND UPPER(LTRIM(RTRIM(ISNULL(D.Usuario, '')))) NOT IN
          ('', 'NOVO', 'WHATSAPP', 'CLIENTE', 'IA', 'EVOLUTTECH', 'BOT', 'SISTEMA', 'AUTOMATICO')
) A
OUTER APPLY (
    SELECT MIN(D.DataHora) AS AguardandoDesde
    FROM TicketChamadoD D
    WHERE D.CodEmp = T.CodEmp AND D.CodTicketChamadoC = T.Codigo
      AND ISNULL(D.EnvioCliente, 'N') = 'S'
      AND ISNULL(D.MensagemExcluida, 'N') = 'N'
      -- Só mensagem que ninguém do suporte viu ainda (gravado no banco: vale depois de reiniciar o HELP).
      -- Abriu o ticket = parou de contar; volta só quando o cliente mandar mensagem nova.
      AND ISNULL(D.LidoSuporte, 'N') <> 'S'
      AND (A.UltimaResposta IS NULL OR D.DataHora > A.UltimaResposta)
) E
WHERE T.CodEmp = @CodEmp
  AND ISNULL(T.CodSituacao, 1) <> 3
  AND ISNULL(T.ChatInterno, 'N') <> 'S'
  AND (
        ISNULL(T.Novo, 'N') = 'S'
        OR (
            ISNULL(T.CodSituacao, 1) = 1
            AND UPPER(LTRIM(RTRIM(ISNULL(T.UsuarioUltimaGravacao, ''))))
                IN ('', 'NOVO', 'WHATSAPP', 'CLIENTE', 'BOT', 'SISTEMA')
        )
      )
ORDER BY
    CASE WHEN ISNULL(T.Novo, 'N') = 'S' THEN 0 ELSE 1 END,
    ISNULL(T.DataHoraUltimaGravacao, T.DataHoraAbertura) DESC";

            using var cmd = new SqlCommand(sql, con);
            AddCodEmp(cmd, codEmp);
            using var rd = await cmd.ExecuteReaderAsync();

            while (await rd.ReadAsync())
            {
                lista.Add(new TicketChamadoCModel
                {
                    Codigo = rd.IsDBNull(0) ? 0 : rd.GetInt32(0),
                    CodSetor = rd.IsDBNull(1) ? 1 : rd.GetInt32(1),
                    CodCliente = rd.IsDBNull(2) ? 0 : rd.GetInt32(2),
                    NomeCliente = rd.IsDBNull(3) ? null : rd.GetString(3),
                    ApelidoCliente = rd.IsDBNull(4) ? null : rd.GetString(4),
                    Assunto = rd.IsDBNull(5) ? "" : rd.GetString(5),
                    Usuario = rd.IsDBNull(6) ? null : rd.GetString(6),
                    UsuarioAbertura = rd.IsDBNull(7) ? null : rd.GetString(7),
                    CodSituacao = rd.IsDBNull(8) ? 1 : rd.GetInt32(8),
                    DataHoraAbertura = rd.IsDBNull(9) ? DateTime.Now : rd.GetDateTime(9),
                    DataHoraUltimaGravacao = rd.IsDBNull(10)
                        ? (rd.IsDBNull(9) ? DateTime.Now : rd.GetDateTime(9))
                        : rd.GetDateTime(10),
                    Novo = rd.IsDBNull(11) ? "N" : rd.GetString(11),
                    CodTipo = rd.IsDBNull(12) ? 1 : rd.GetInt32(12),
                    Prioridade = rd.IsDBNull(13) ? 2 : rd.GetInt32(13),
                    UsuarioUltimaGravacao = rd.IsDBNull(14) ? "" : rd.GetString(14),
                    ResponsavelIndisponivel = !rd.IsDBNull(15) && rd.GetInt32(15) == 1,
                    AguardandoDesde = rd.IsDBNull(16) ? null : rd.GetDateTime(16)
                });
            }

            return lista;
        }

        public async Task<TicketChamadoCModel?> BuscarTicketPorCodigoCAsync(int codigo, int codEmp)
        {
            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();

            var sql = "SELECT TOP 1 Codigo FROM TicketChamadoC WHERE Codigo = @Codigo AND CodEmp = @CodEmp";
            using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@Codigo", codigo);
            cmd.Parameters.AddWithValue("@CodEmp", codEmp);

            var result = await cmd.ExecuteScalarAsync();
            return result == null || result == DBNull.Value ? null : new TicketChamadoCModel { Codigo = Convert.ToInt32(result) };
        }

        public async Task<int?> BuscarTicketPorCodigoDAsync(int codigoD, int codEmp)
        {
            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();

            var sql = @"
        SELECT TOP 1 CodTicketChamadoC
        FROM TicketChamadoD
        WHERE Codigo = @Codigo AND CodEmp = @CodEmp";

            using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@Codigo", codigoD);
            cmd.Parameters.AddWithValue("@CodEmp", codEmp);

            var result = await cmd.ExecuteScalarAsync();
            return result == null || result == DBNull.Value ? null : Convert.ToInt32(result);
        }

        public Task<(bool Sucesso, string Mensagem)> AcessarRemotoClienteAsync(string codigoAcesso)
        {
            if (string.IsNullOrWhiteSpace(codigoAcesso))
                return Task.FromResult((false, "Código de acesso não informado."));

            var ip = "127.0.0.1";
            var port = 5100;
            var privateKey = "HDTk1Zns3OI1kyG4JlajvL3Nrl6ZduZWH0/XPMbd9JI=";

            var senhaPadrao = "evolut91401149";

            try
            {
                codigoAcesso = LimparEntradaAcessoRemoto(codigoAcesso);
                senhaPadrao = LimparEntradaAcessoRemoto(senhaPadrao);

                var result = KHelpDeskIntegraNative.Connect(
                    ip,
                    port,
                    privateKey,
                    codigoAcesso,
                    senhaPadrao
                );

                if (result.Success)
                {
                    _monitor.Log(LogCategory.Sistema, LogSeverity.Success,    // ← ADD
                        $"Acesso remoto iniciado — código {codigoAcesso}");
                    return Task.FromResult((true, "Acesso remoto iniciado com sucesso."));
                }

                var erro = string.IsNullOrWhiteSpace(result.ErrorMessage)
                    ? result.Data
                    : result.ErrorMessage;

                _monitor.Log(LogCategory.Sistema, LogSeverity.Warning,    // ← ADD
    $"Falha no acesso remoto — {erro}");
                return Task.FromResult((false, $"Falha ao iniciar acesso remoto: {erro}"));
            }
            catch (DllNotFoundException)
            {
                return Task.FromResult((false, "DLL KHelpDesk não encontrada. Verifique se ela está junto do executável."));
            }
            catch (BadImageFormatException)
            {
                return Task.FromResult((false, "Arquitetura incompatível entre o sistema e a DLL. Verifique x86/x64."));
            }
            catch (Exception ex)
            {
                return Task.FromResult((false, "Erro ao iniciar acesso remoto: " + ex.Message));
            }
        }

        private static string LimparEntradaAcessoRemoto(string? valor)
        {
            if (valor == null)
                return "";

            return valor
                .Replace("\r", "")
                .Replace("\n", "")
                .Replace("\t", "")
                .Replace("\u200B", "")
                .Replace("\uFEFF", "")
                .Trim();
        }

        public async Task<List<AcessoRemotoModel>> BuscarAcessosRemotosAsync(string termo)
        {
            var lista = new List<AcessoRemotoModel>();

            using var con = new SqlConnection(_conn);
            await con.OpenAsync();

            var sql = @"
SELECT TOP 100
    A.Codigo,
    A.CodCliente,
    ISNULL(C.Apelido, C.Nome) AS NomeCliente,
    A.NomeComputador,
    A.CodigoAcesso
FROM ClienteAcessoRemoto A
INNER JOIN Cliente C ON C.Codigo = A.CodCliente AND C.CodEmp = A.CodEmp
WHERE A.CodEmp = @CodEmp
  AND (
        @Termo = ''
        OR C.Nome LIKE @Busca
        OR C.Apelido LIKE @Busca
        OR A.NomeComputador LIKE @Busca
        OR A.CodigoAcesso LIKE @Busca
      )
ORDER BY ISNULL(C.Apelido, C.Nome), A.NomeComputador";

            using var cmd = new SqlCommand(sql, con);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@Termo", termo?.Trim() ?? "");
            cmd.Parameters.AddWithValue("@Busca", "%" + (termo?.Trim() ?? "") + "%");

            using var rd = await cmd.ExecuteReaderAsync();
            while (await rd.ReadAsync())
            {
                lista.Add(new AcessoRemotoModel
                {
                    Codigo = Convert.ToInt32(rd["Codigo"]),
                    CodCliente = Convert.ToInt32(rd["CodCliente"]),
                    NomeCliente = rd["NomeCliente"]?.ToString() ?? "",
                    NomeComputador = rd["NomeComputador"]?.ToString() ?? "",
                    CodigoAcesso = rd["CodigoAcesso"]?.ToString() ?? ""
                });
            }

            return lista;
        }

        /// <summary>
        /// Finalizados para o quadro/lista. Sem filtro: os 300 mais recentes.
        /// Com filtro (cliente, assunto, responsável, tipo, prioridade, período): o filtro vai para o banco,
        /// para achar também os finalizados antigos (antes só os 300 últimos da empresa entravam na busca).
        /// </summary>
        public async Task<List<TicketChamadoCModel>> ListarChamadosFinalizadosAsync(
            int? codCliente = null, string? assunto = null, string? responsavel = null,
            int? codTipo = null, int? prioridade = null, DateTime? dataInicial = null, DateTime? dataFinal = null)
        {
            var lista = new List<TicketChamadoCModel>();
            assunto = string.IsNullOrWhiteSpace(assunto) ? null : assunto.Trim();
            responsavel = string.IsNullOrWhiteSpace(responsavel) ? null : responsavel.Trim();
            var filtrado = codCliente.HasValue || assunto != null || responsavel != null || codTipo.HasValue
                           || prioridade.HasValue || dataInicial.HasValue || dataFinal.HasValue;

            using var con = new SqlConnection(_conn);
            await con.OpenAsync();

            var sql = @"
SELECT TOP (@Limite)
    T.Codigo, T.CodSetor, T.CodCliente,
    C.Nome AS NomeCliente, C.Apelido AS ApelidoCliente,
    T.Assunto, T.Usuario, T.UsuarioAbertura, T.CodSituacao,
    T.DataHoraAbertura, T.DataHoraUltimaGravacao, T.Novo,
    ISNULL(T.CodTipo, 1) AS CodTipo,
    ISNULL(T.Prioridade, 2) AS Prioridade,
    F.FotoUrl AS FotoClienteUrl
FROM TicketChamadoC T
LEFT JOIN Cliente C ON C.Codigo = T.CodCliente AND C.CodEmp = T.CodEmp
LEFT JOIN ClienteWhatsAppFoto F
       ON F.CodEmp = T.CodEmp
      AND F.Telefone = REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(ISNULL(T.TelefoneWhatsApp, ''), '+', ''), ' ', ''), '-', ''), '(', ''), ')', ''), '.', '')
WHERE T.CodEmp = @CodEmp
  AND T.CodSituacao = 3
  AND ISNULL(T.ChatInterno, 'N') <> 'S'
  AND (@CodCliente IS NULL OR T.CodCliente = @CodCliente)
  AND (@Assunto IS NULL OR T.Assunto LIKE '%' + @Assunto + '%')
  AND (@Responsavel IS NULL OR LTRIM(RTRIM(T.Usuario)) = @Responsavel)
  AND (@CodTipo IS NULL OR ISNULL(T.CodTipo, 1) = @CodTipo)
  AND (@Prioridade IS NULL OR ISNULL(T.Prioridade, 2) = @Prioridade)
  AND (@De IS NULL OR T.DataHoraAbertura >= @De)
  AND (@Ate IS NULL OR T.DataHoraAbertura < @Ate)
ORDER BY ISNULL(T.DataHoraUltimaGravacao, T.DataHoraAbertura) DESC";

            using var cmd = new SqlCommand(sql, con);
            AddCodEmp(cmd);
            cmd.Parameters.Add("@Limite", SqlDbType.Int).Value = filtrado ? 2000 : 300;
            cmd.Parameters.Add("@CodCliente", SqlDbType.Int).Value = (object?)codCliente ?? DBNull.Value;
            cmd.Parameters.Add("@Assunto", SqlDbType.NVarChar, 200).Value = (object?)assunto?.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]") ?? DBNull.Value;
            cmd.Parameters.Add("@Responsavel", SqlDbType.VarChar, 50).Value = (object?)responsavel ?? DBNull.Value;
            cmd.Parameters.Add("@CodTipo", SqlDbType.Int).Value = (object?)codTipo ?? DBNull.Value;
            cmd.Parameters.Add("@Prioridade", SqlDbType.Int).Value = (object?)prioridade ?? DBNull.Value;
            cmd.Parameters.Add("@De", SqlDbType.DateTime).Value = (object?)dataInicial?.Date ?? DBNull.Value;
            cmd.Parameters.Add("@Ate", SqlDbType.DateTime).Value = (object?)dataFinal?.Date.AddDays(1) ?? DBNull.Value;
            using var rd = await cmd.ExecuteReaderAsync();

            while (await rd.ReadAsync())
            {
                lista.Add(new TicketChamadoCModel
                {
                    Codigo = rd.GetInt32(0),
                    CodSetor = rd.GetInt32(1),
                    CodCliente = rd.GetInt32(2),
                    NomeCliente = rd.IsDBNull(3) ? null : rd.GetString(3),
                    ApelidoCliente = rd.IsDBNull(4) ? null : rd.GetString(4),
                    Assunto = rd.GetString(5),
                    Usuario = rd.IsDBNull(6) ? null : rd.GetString(6),
                    UsuarioAbertura = rd.IsDBNull(7) ? null : rd.GetString(7),
                    CodSituacao = rd.GetInt32(8),
                    DataHoraAbertura = rd.GetDateTime(9),
                    DataHoraUltimaGravacao = rd.IsDBNull(10) ? rd.GetDateTime(9) : rd.GetDateTime(10),
                    Novo = rd.IsDBNull(11) ? "N" : rd.GetString(11),
                    CodTipo = rd.GetInt32(12),
                    Prioridade = rd.GetInt32(13),
                    FotoClienteUrl = rd.IsDBNull(14) ? null : rd.GetString(14)
                });
            }

            return lista;
        }

        // ═══════════════════════════════════════════════════════════════════════
        // WHATSAPP — recebimento e saudação automática
        // ═══════════════════════════════════════════════════════════════════════

        public Task ProcessarMensagemWhatsAppAsync(string telefoneBruto, string texto)
        {
            return ProcessarMensagemWhatsAppAsync(telefoneBruto, texto, 0, 2);
        }

        public async Task ProcessarMensagemWhatsAppAsync(string telefoneBruto, string texto, int codInstancia)
        {
            await ProcessarMensagemWhatsAppAsync(telefoneBruto, texto, codInstancia, 0);
        }

        public async Task ProcessarMensagemWhatsAppAsync(string telefoneBruto, string texto, int codInstancia, int codEmpInformado)
        {
            Log("ProcessarMensagemWhatsAppAsync CHAMADO | Telefone=" + telefoneBruto + " | Texto=" + texto + " | CodInstancia=" + codInstancia + " | CodEmpInformado=" + codEmpInformado);

            string telefone = SoDigitos(telefoneBruto);
            Log("Telefone normalizado: " + telefone);

            using var con = new SqlConnection(_conn);
            await con.OpenAsync();

            var codEmpMensagem = await ObterCodEmpPorInstanciaAsync(con, codInstancia, codEmpInformado);
            Log("CodEmp resolvido pela instância WhatsApp: " + codEmpMensagem);

            // ── 1. Descobre CodCliente pelo histórico de tickets ─────────────────
            int? codClienteRelacionando = null;

            var variantes = GerarVariantesTelefone(telefone);

            if (variantes.Any())
            {
                var paramNomes = variantes.Select((_, i) => "@T" + i).ToList();

                using var cmdBusca = new SqlCommand($@"
SELECT TOP 1 CodCliente
FROM TicketChamadoC
WHERE CodEmp = @CodEmp
  AND REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(
          ISNULL(TelefoneWhatsApp,''),
      '(',''),')',''),'-',''),' ',''),'+','')
      IN ({string.Join(",", paramNomes)})
  AND ISNULL(CodCliente,0) > 0
ORDER BY Codigo DESC", con);

                AddCodEmp(cmdBusca, codEmpMensagem);
                for (int i = 0; i < variantes.Count; i++)
                    cmdBusca.Parameters.AddWithValue(paramNomes[i], variantes[i]);

                var result = await cmdBusca.ExecuteScalarAsync();
                if (result != null && result != DBNull.Value)
                    codClienteRelacionando = Convert.ToInt32(result);
            }

            // ── 1b. Fallback: busca cliente pela coluna Celular na tabela Cliente ─
            if (codClienteRelacionando == null && variantes.Any())
            {
                var paramNomes2 = variantes.Select((_, i) => "@C" + i).ToList();

                const string LIMPA = @"REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(
    ISNULL({0},''),
'(',''),')',''),'-',''),' ',''),'+',''),'.',''),'/','')";

                var limpaCelular = string.Format(LIMPA, "Celular");
                var limpaTelefone = string.Format(LIMPA, "Telefone");

                using var cmdCliente = new SqlCommand($@"
SELECT TOP 1 Codigo
FROM Cliente
WHERE CodEmp = @CodEmp
  AND (
       {limpaCelular}  IN ({string.Join(",", paramNomes2)})
    OR {limpaTelefone} IN ({string.Join(",", paramNomes2)})
  )
ORDER BY
    CASE WHEN ISNULL(ClienteMensalista,'N') = 'S' THEN 0 ELSE 1 END,
    Codigo DESC", con);

                AddCodEmp(cmdCliente, codEmpMensagem);
                for (int i = 0; i < variantes.Count; i++)
                    cmdCliente.Parameters.AddWithValue(paramNomes2[i], variantes[i]);

                var resultCliente = await cmdCliente.ExecuteScalarAsync();
                if (resultCliente != null && resultCliente != DBNull.Value)
                {
                    codClienteRelacionando = Convert.ToInt32(resultCliente);
                    Log($"[CLIENTE] Encontrado via tabela Cliente: CodCliente={codClienteRelacionando}");
                }
            }

            Log("CodCliente relacionado: " + (codClienteRelacionando?.ToString() ?? "nenhum"));

            // ── 1c. Busca nome do contato pelo histórico de tickets do cliente ────
            // ── 1c. Busca nome do contato pelo telefone usando o mesmo método do modal ────
            string? nomeContato = null;
            if (codClienteRelacionando.HasValue)
            {
                var paramNomes3 = variantes.Select((_, i) => "@N" + i).ToList();

                using var cmdContato = new SqlCommand($@"
        SELECT TOP 1
            ISNULL(
                NULLIF(
                    CASE
                        WHEN LTRIM(RTRIM(ISNULL(UsuarioAbertura,''))) <> ''
                         AND NOT EXISTS (
                            SELECT 1 FROM Usuario U
                            WHERE U.CodEmp = @CodEmp
                              AND UPPER(LTRIM(RTRIM(U.Usuario)))
                                = UPPER(LTRIM(RTRIM(UsuarioAbertura)))
                              AND ISNULL(U.Inativo,'N') = 'N'
                              AND ISNULL(U.Help,'N') = 'S'
                         )
                        THEN LTRIM(RTRIM(UsuarioAbertura))
                        ELSE NULL
                    END
                ,''),
                'Contato'
            ) AS Nome
        FROM TicketChamadoC
        WHERE CodEmp = @CodEmp
          AND CodCliente = @CodCliente
          AND REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(
                  ISNULL(TelefoneWhatsApp,''),
              '(',''),')',''),'-',''),' ',''),'+','')
              IN ({string.Join(",", paramNomes3)})
          AND ISNULL(TelefoneWhatsApp,'') <> ''
        ORDER BY Codigo DESC", con);

                AddCodEmp(cmdContato, codEmpMensagem);
                cmdContato.Parameters.AddWithValue("@CodCliente", codClienteRelacionando.Value);
                for (int i = 0; i < variantes.Count; i++)
                    cmdContato.Parameters.AddWithValue(paramNomes3[i], variantes[i]);

                var r = await cmdContato.ExecuteScalarAsync();
                var nome = r?.ToString()?.Trim();
                // Ignora o fallback genérico "Contato"
                nomeContato = nome == "Contato" ? null : nome;
                Log($"[CONTATO] Nome encontrado: '{nomeContato}' para cliente {codClienteRelacionando}");
            }

            Log("CodCliente relacionado: " + (codClienteRelacionando?.ToString() ?? "nenhum"));

            // ── 2. Verifica se já existe ticket aberto para este telefone ─────────
            int? ticketAberto = null;

            if (variantes.Any())
            {
                var paramAberto = variantes.Select((_, i) => "@A" + i).ToList();

                using var cmdAberto = new SqlCommand($@"
        SELECT TOP 1 Codigo
        FROM TicketChamadoC
        WHERE CodEmp = @CodEmp
          AND REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(
                  ISNULL(TelefoneWhatsApp,''),
              '(',''),')',''),'-',''),' ',''),'+','')
              IN ({string.Join(",", paramAberto)})
          AND ISNULL(CodSituacao, 1) <> 3
        ORDER BY ISNULL(DataHoraUltimaGravacao, DataHoraAbertura) DESC, Codigo DESC", con);

                AddCodEmp(cmdAberto, codEmpMensagem);
                for (int i = 0; i < variantes.Count; i++)
                    cmdAberto.Parameters.AddWithValue(paramAberto[i], variantes[i]);

                var result = await cmdAberto.ExecuteScalarAsync();
                if (result != null && result != DBNull.Value)
                    ticketAberto = Convert.ToInt32(result);
            }

            int codTicket;

            Log("Ticket aberto encontrado: " + (ticketAberto?.ToString() ?? "nenhum - criará novo"));

            if (ticketAberto.HasValue)
            {
                codTicket = ticketAberto.Value;
                Log("Usando ticket existente #" + codTicket);
                _monitor.Log(LogCategory.Tickets, LogSeverity.Info,    // ← ADD
                    $"Mensagem WhatsApp recebida — ticket existente #{codTicket}",
                    $"telefone={telefone}");

                // ── 2b. Se o ticket aberto está sem cliente mas agora temos um, vincula ──
                if (codClienteRelacionando.HasValue)
                {
                    using var cmdVincular = new SqlCommand(@"
                UPDATE TicketChamadoC
                SET CodCliente = @CodCliente
                WHERE Codigo = @Cod AND CodEmp = @CodEmp
                  AND ISNULL(CodCliente, 0) = 0", con);
                    AddCodEmp(cmdVincular, codEmpMensagem);
                    cmdVincular.Parameters.AddWithValue("@CodCliente", codClienteRelacionando.Value);
                    cmdVincular.Parameters.AddWithValue("@Cod", codTicket);
                    var rowsVinculados = await cmdVincular.ExecuteNonQueryAsync();
                    if (rowsVinculados > 0)
                        Log($"[CLIENTE] Ticket #{codTicket} vinculado ao cliente {codClienteRelacionando} via UPDATE");
                }

                using var cmdUpdate = new SqlCommand(@"
            UPDATE TicketChamadoC
            SET UsuarioUltimaGravacao = 'CLIENTE',
                DataHoraUltimaGravacao = GETDATE(),
                Novo = 'S',
                Usuario = CASE
                    WHEN EXISTS (
                        SELECT 1 FROM Usuario U
                        WHERE U.CodEmp = @CodEmp
  AND UPPER(LTRIM(RTRIM(U.Usuario))) = UPPER(LTRIM(RTRIM(TicketChamadoC.Usuario)))
  AND ISNULL(U.Online, 'N') = 'S'
  AND ISNULL(U.Help, 'N') = 'S'
                    )
                    THEN TicketChamadoC.Usuario
                    ELSE 'NOVO'
                END
            WHERE Codigo = @Cod AND CodEmp = @CodEmp", con);

                AddCodEmp(cmdUpdate, codEmpMensagem);
                cmdUpdate.Parameters.AddWithValue("@Cod", codTicket);
                await cmdUpdate.ExecuteNonQueryAsync();

                Log("UPDATE responsavel executado para ticket #" + codTicket);
            }
            else
            {
                // ── 3. Cria novo ticket ───────────────────────────────────────────
                using (var cmdC = new SqlCommand(@"
            DECLARE @NovoTicket TABLE (Codigo INT);

            INSERT INTO TicketChamadoC
(CodEmp, 
    Status, CodSetor, CodCategoria,
    DataAbertura, DataHoraAbertura,
    Usuario, UsuarioUltimaGravacao, DataHoraUltimaGravacao,
    CodCliente, TelefoneWhatsApp, Assunto,
    CodSituacao, Novo, CodTipo, CodInstanciaWhatsApp,
    UsuarioAbertura
)
OUTPUT INSERTED.Codigo INTO @NovoTicket
VALUES
(
    @CodEmp, 1, 1, NULL,
    GETDATE(), GETDATE(),
    'WHATSAPP', 'WHATSAPP', GETDATE(),
    @CodCliente, @Telefone, @Assunto,
    1, 'S', 5, @CodInstancia,
    @NomeContato
);

            SELECT Codigo FROM @NovoTicket;", con))
                {
                    string assunto = "[WhatsApp] " + (
                        texto.Length > 50 ? texto.Substring(0, 50) + "..." : texto
                    );

                    AddCodEmp(cmdC, codEmpMensagem);
                    cmdC.Parameters.AddWithValue("@Assunto", assunto);
                    // ← antes passava 0 quando null; agora mantém 0 mas já temos
                    //   o fallback do passo 1b preenchendo codClienteRelacionando
                    cmdC.Parameters.Add("@CodCliente", SqlDbType.Int).Value =
                        codClienteRelacionando ?? 0;
                    cmdC.Parameters.AddWithValue("@Telefone", telefone);
                    cmdC.Parameters.AddWithValue("@CodInstancia", codInstancia);

                    codTicket = Convert.ToInt32(await cmdC.ExecuteScalarAsync());
                    Log($"Novo ticket criado: #{codTicket} | CodCliente={codClienteRelacionando ?? 0}");
                    _monitor.Log(LogCategory.Tickets, LogSeverity.Info,    // ← ADD
                        $"Novo ticket criado via WhatsApp #{codTicket}",
                        $"telefone={telefone} cliente={codClienteRelacionando ?? 0}");
                }

                using (var cmdTel = new SqlCommand(@"
            INSERT INTO TicketChamadoD
            (CodEmp, CodTicketChamadoC, Anotacao, DataHora, Usuario, CodInstancia)
            VALUES (@CodEmp, @Cod, @Texto, GETDATE(), 'WHATSAPP', @CodInstancia)", con))
                {
                    AddCodEmp(cmdTel, codEmpMensagem);
                    cmdTel.Parameters.AddWithValue("@Cod", codTicket);
                    cmdTel.Parameters.AddWithValue("@Texto", $"Celular WhatsApp: {telefone}");
                    cmdTel.Parameters.AddWithValue("@CodInstancia", codInstancia);
                    await cmdTel.ExecuteNonQueryAsync();
                }
            }

            Log("Ticket final para mensagem: #" + codTicket);

            // ── 4. Insere a mensagem do cliente ──────────────────────────────────
            using (var cmdMsg = new SqlCommand(@"
                INSERT INTO TicketChamadoD
                (CodEmp, 
                    CodTicketChamadoC, Anotacao, DataHora,
                    Usuario, EnvioCliente, LidoSuporte, StatusWhatsApp, CodInstancia
                )
                VALUES
                (
                    @CodEmp, @Cod, @Texto, GETDATE(),
                    'CLIENTE', 'S', 'N', 'received', @CodInstancia
                )", con))
            {
                AddCodEmp(cmdMsg, codEmpMensagem);
                cmdMsg.Parameters.AddWithValue("@Cod", codTicket);
                cmdMsg.Parameters.AddWithValue("@Texto", texto);
                cmdMsg.Parameters.AddWithValue("@CodInstancia", codInstancia);
                await cmdMsg.ExecuteNonQueryAsync();
                Log("Mensagem do cliente inserida no ticket #" + codTicket);
            }

            // ── 5. Dispara saudação automática em background ─────────────────────
            // Não bloqueia o retorno do webhook.
            var _codTicketSaudacao = codTicket;
            var _codEmpSaudacao = codEmpMensagem;
            _ = Task.Run(async () =>
            {
                try
                {
                    Log("[SAUDACAO] Iniciando para ticket #" + _codTicketSaudacao);
                    await ProcessarSaudacaoAutomaticaAsync(_codTicketSaudacao, _codEmpSaudacao);
                    Log("[SAUDACAO] Concluido para ticket #" + _codTicketSaudacao);
                }
                catch (Exception exSaudacao)
                {
                    Log("[SAUDACAO] ERRO ticket #" + _codTicketSaudacao + ": " + exSaudacao.Message + " | " + exSaudacao.StackTrace);
                }
            });

            // ── 6. Analisa contexto do cliente em background ─────────────────────
            var _codTicketAnalise = codTicket;
            var _codEmpAnalise = codEmpMensagem;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(3)); // aguarda chegar mais mensagens

                    // No máximo uma análise por ticket a cada 15 min (antes era a cada mensagem do cliente)
                    var agoraAnalise = DateTime.Now;
                    if (_ultimaAnaliseContexto.TryGetValue(_codTicketAnalise, out var ultimaAnalise)
                        && agoraAnalise - ultimaAnalise < TimeSpan.FromMinutes(15))
                        return;
                    _ultimaAnaliseContexto[_codTicketAnalise] = agoraAnalise;
                    if (_ultimaAnaliseContexto.Count > 5000)
                        foreach (var velho in _ultimaAnaliseContexto.Where(k => agoraAnalise - k.Value > TimeSpan.FromHours(1)).Select(k => k.Key).ToList())
                            _ultimaAnaliseContexto.TryRemove(velho, out _);

                    if (!LimiteDiarioIa.Consumir(LimiteDiarioIa.AnaliseContexto)) return;   // trava de gasto do dia
                    await AnalisarContextoClienteAsync(_codTicketAnalise, _codEmpAnalise);
                }
                catch (Exception ex)
                {
                    Log("[ANALISE] ERRO: " + ex.Message);
                }
            });
        }

        /// <summary>
        /// Orquestra o fluxo de saudação automática:
        ///   1. Verifica se é a 1ª mensagem do cliente neste ticket
        ///   2. Trava contra duplicata (race condition)
        ///   3. Gera saudação via IA e salva
        ///   4. Aguarda 5 segundos
        ///   5. Se nenhum atendente humano respondeu → envia mensagem de aguarde
        /// </summary>
        private async Task ProcessarSaudacaoAutomaticaAsync(int codTicket, int codEmp)
        {
            Log($"[SAUDACAO] ProcessarSaudacaoAutomaticaAsync ticket #{codTicket}");

            using var con = new SqlConnection(_conn);
            await con.OpenAsync();

            // Limpa travas expiradas (> 2 min)
            using (var cmdLimpa = new SqlCommand(@"
        DELETE FROM TicketChamadoD
        WHERE CodEmp = @CodEmp
          AND ISNULL(StatusWhatsApp, '') = 'ia_processing'
          AND Anotacao = '[IA_PROCESSANDO]'
          AND DataHora < DATEADD(MINUTE, -2, GETDATE())", con))
            {
                AddCodEmp(cmdLimpa, codEmp);
                await cmdLimpa.ExecuteNonQueryAsync();
            }

            var ehPrimeira = await EhPrimeiraMensagemClienteAsync(con, codTicket, codEmp);
            Log($"[SAUDACAO] EhPrimeiraMensagem={ehPrimeira} para ticket #{codTicket}");
            if (!ehPrimeira)
            {
                _monitor.Log(LogCategory.Tickets, LogSeverity.Info,
                    $"Saudação ignorada — não é 1ª mensagem ticket #{codTicket}");
                return;
            }

            var travou = await TentarTravarRespostaIaWhatsappAsync(con, codTicket, codEmp);
            Log($"[SAUDACAO] TentarTravar={travou} para ticket #{codTicket}");
            if (!travou)
            {
                _monitor.Log(LogCategory.Tickets, LogSeverity.Warning,
                    $"Saudação ignorada — trava já existe ticket #{codTicket}");
                return;
            }

            var nomeCliente = await BuscarNomeClienteDoTicketAsync(con, codTicket, codEmp);
            Log($"[SAUDACAO] NomeCliente='{nomeCliente}' para ticket #{codTicket}");

            await GerarSomenteSaudacaoWhatsappAsync(con, codTicket, nomeCliente, codEmp);
            Log($"[SAUDACAO] Saudacao salva para ticket #{codTicket}");

            await Task.Delay(TimeSpan.FromSeconds(5));
            await EnviarMensagemAguardarAsync(codTicket, nomeCliente, codEmp);
            Log($"[SAUDACAO] Aguarde salvo para ticket #{codTicket}");
        }

        /// <summary>
        /// Retorna true quando o atendente ainda NÃO respondeu após a última mensagem do cliente.
        /// Isso cobre tanto ticket novo quanto ticket reaberto pelo cliente.
        /// Lógica:
        ///   1. Pega o DataHora da mensagem mais recente do cliente (received)
        ///   2. Verifica se existe alguma resposta de atendente humano APÓS esse momento
        ///   3. Se não existe → deve enviar saudação
        /// </summary>
        private async Task<bool> EhPrimeiraMensagemClienteAsync(SqlConnection con, int codTicket, int codEmp)
        {
            // Pega o momento da última mensagem do cliente
            DateTime? ultimaMsgCliente = null;

            using (var cmdUltima = new SqlCommand(@"
                SELECT TOP 1 DataHora
                FROM TicketChamadoD
                WHERE CodTicketChamadoC = @CodTicket AND CodEmp = @CodEmp
                  AND ISNULL(EnvioCliente, 'N') = 'S'
                  AND ISNULL(StatusWhatsApp, '') = 'received'
                  AND ISNULL(MensagemExcluida, 'N') = 'N'
                  AND ISNULL(Anotacao, '') <> ''
                ORDER BY DataHora DESC, Codigo DESC", con))
            {
                AddCodEmp(cmdUltima, codEmp);
                cmdUltima.Parameters.AddWithValue("@CodTicket", codTicket);
                var r = await cmdUltima.ExecuteScalarAsync();
                if (r == null || r == DBNull.Value) return false;
                ultimaMsgCliente = Convert.ToDateTime(r);
            }

            if (ultimaMsgCliente == null) return false;

            // Verifica se atendente humano já respondeu APÓS a última mensagem do cliente
            using var cmdAtend = new SqlCommand(@"
                SELECT COUNT(1)
                FROM TicketChamadoD
                WHERE CodTicketChamadoC = @CodTicket AND CodEmp = @CodEmp
                  AND ISNULL(EnvioCliente, 'N') = 'N'
                  AND ISNULL(MensagemExcluida, 'N') = 'N'
                  AND DataHora > @UltimaMsgCliente
                  AND ISNULL(StatusWhatsApp, '') NOT IN
                      ('ia_processing', 'saudacao_auto', 'aguarde_auto')
                  AND UPPER(ISNULL(Usuario, '')) NOT IN
                      ('WHATSAPP','CLIENTE','IA','EVOLUTTECH','BOT','SISTEMA')", con);

            AddCodEmp(cmdAtend, codEmp);
            cmdAtend.Parameters.AddWithValue("@CodTicket", codTicket);
            cmdAtend.Parameters.AddWithValue("@UltimaMsgCliente", ultimaMsgCliente.Value);

            // Retorna true se NENHUM atendente respondeu ainda
            return Convert.ToInt32(await cmdAtend.ExecuteScalarAsync()) == 0;
        }

        /// <summary>
        /// Insere trava 'ia_processing' de forma atômica.
        /// Verifica se já existe saudação/trava APÓS a última mensagem do cliente.
        /// Se a saudação for de uma conversa anterior → permite nova saudação.
        /// </summary>
        private async Task<bool> TentarTravarRespostaIaWhatsappAsync(SqlConnection con, int codTicket, int codEmp)
        {
            using var cmd = new SqlCommand(@"
                DECLARE @UltimaMsgCliente DATETIME;

                SELECT TOP 1 @UltimaMsgCliente = DataHora
                FROM TicketChamadoD
                WHERE CodTicketChamadoC = @CodTicket AND CodEmp = @CodEmp
                  AND ISNULL(EnvioCliente, 'N') = 'S'
                  AND ISNULL(StatusWhatsApp, '') = 'received'
                  AND ISNULL(MensagemExcluida, 'N') = 'N'
                ORDER BY DataHora DESC, Codigo DESC;

                IF NOT EXISTS (
                    SELECT 1 FROM TicketChamadoD
                    WHERE CodTicketChamadoC = @CodTicket AND CodEmp = @CodEmp
                      AND DataHora >= ISNULL(@UltimaMsgCliente, '2000-01-01')
                      AND (
                          ISNULL(StatusWhatsApp, '') IN ('ia_processing', 'saudacao_auto', 'aguarde_auto')
                      )
                )
                BEGIN
                    INSERT INTO TicketChamadoD
                    (CodEmp, 
                        CodTicketChamadoC, Anotacao, DataHora, Usuario,
                        EnvioCliente, LidoCliente, LidoSuporte,
                        StatusWhatsApp, MensagemExcluida
                    )
                    VALUES
                    (
                        @CodEmp, @CodTicket, '[IA_PROCESSANDO]', GETDATE(), 'EvolutTech',
                        'N', 'N', 'S',
                        'ia_processing', 'N'
                    );
                    SELECT 1;
                END
                ELSE
                    SELECT 0;", con);

            AddCodEmp(cmd, codEmp);
            cmd.Parameters.AddWithValue("@CodTicket", codTicket);
            return Convert.ToInt32(await cmd.ExecuteScalarAsync()) == 1;
        }

        /// <summary>
        /// Gera apenas a saudação (sem responder o conteúdo da mensagem).
        /// Personaliza com o nome do cliente se disponível.
        /// Protege contra frases de atendimento retornadas pela IA.
        /// Salva com StatusWhatsApp = 'saudacao_auto' → não aparece como 'pending'.
        /// </summary>
        private async Task GerarSomenteSaudacaoWhatsappAsync(
            SqlConnection con,
            int codTicket,
            string? nomeCliente,
            int codEmp)
        {
            var agora = ObterHoraBrasil();
            var periodo = agora.Hour >= 5 && agora.Hour < 12 ? "MANHA" : "TARDE";
            var cumpr = periodo == "MANHA" ? "Bom dia" : "Boa tarde";
            Log($"[SAUDACAO] GerarSaudacao | hora={agora.Hour} periodo={periodo} ticket={codTicket}");

            string saudacao;

            try
            {
                Log($"[SAUDACAO] Chamando GenerateWhatsAppGreetingOnlyAsync...");
                saudacao = await _openAi.GenerateWhatsAppGreetingOnlyAsync(periodo);
                saudacao = saudacao?.Trim() ?? "";
                Log($"[SAUDACAO] IA retornou: '{saudacao}'");

                // Injeta nome se a IA não usou
                if (!string.IsNullOrWhiteSpace(nomeCliente)
                    && !saudacao.Contains(nomeCliente, StringComparison.OrdinalIgnoreCase))
                {
                    saudacao = saudacao.EndsWith("!")
                        ? saudacao.Insert(saudacao.LastIndexOf('!'), $", {nomeCliente}")
                        : $"{cumpr}, {nomeCliente}! Tudo bem?";
                }

                // Proteção: bloqueia qualquer frase de atendimento
                if (_termosBloqueadosSaudacao.Any(t =>
                        saudacao.Contains(t, StringComparison.OrdinalIgnoreCase))
                    || string.IsNullOrWhiteSpace(saudacao))
                {
                    saudacao = string.IsNullOrWhiteSpace(nomeCliente)
                        ? $"{cumpr}! Tudo bem?"
                        : $"{cumpr}, {nomeCliente}! Tudo bem?";
                }
            }
            catch (Exception exIa)
            {
                Log($"[SAUDACAO] ERRO na IA: {exIa.Message}");
                _monitor.LogException(LogCategory.Tickets, exIa,    // ← ADD
                    $"GerarSaudacao IA ticket #{codTicket}");
                saudacao = string.IsNullOrWhiteSpace(nomeCliente)
                    ? $"{cumpr}! Tudo bem?"
                    : $"{cumpr}, {nomeCliente}! Tudo bem?";
            }

            Log($"[SAUDACAO] Saudacao final: '{saudacao}'");
            _monitor.Log(LogCategory.Tickets, LogSeverity.Success,    // ← ADD
                $"Saudação gerada ticket #{codTicket}",
                saudacao.Length > 100 ? saudacao[..100] : saudacao);
            await SalvarMensagemAutomaticaAsync(con, codTicket, saudacao, "saudacao_auto", codEmp);
        }

        /// <summary>
        /// Chamado 5 segundos após a saudação.
        /// Se nenhum atendente humano respondeu ainda → envia mensagem de aguarde.
        /// </summary>
        private async Task EnviarMensagemAguardarAsync(int codTicket, string? nomeCliente, int codEmp)
        {
            using var con = new SqlConnection(_conn);
            await con.OpenAsync();

            // Já enviou aguarde APÓS a última mensagem do cliente?
            using (var cmdCheck = new SqlCommand(@"
                DECLARE @UltimaMsgCliente2 DATETIME;
                SELECT TOP 1 @UltimaMsgCliente2 = DataHora
                FROM TicketChamadoD
                WHERE CodTicketChamadoC = @CodTicket AND CodEmp = @CodEmp
                  AND ISNULL(EnvioCliente,'N') = 'S'
                  AND ISNULL(StatusWhatsApp,'') = 'received'
                  AND ISNULL(MensagemExcluida,'N') = 'N'
                ORDER BY DataHora DESC, Codigo DESC;

                SELECT COUNT(1) FROM TicketChamadoD
                WHERE CodTicketChamadoC = @CodTicket AND CodEmp = @CodEmp
                  AND ISNULL(StatusWhatsApp, '') = 'aguarde_auto'
                  AND DataHora >= ISNULL(@UltimaMsgCliente2, '2000-01-01')", con))
            {
                AddCodEmp(cmdCheck, codEmp);
                cmdCheck.Parameters.AddWithValue("@CodTicket", codTicket);
                if (Convert.ToInt32(await cmdCheck.ExecuteScalarAsync()) > 0)
                    return;
            }

            // Atendente humano já respondeu?
            using (var cmdAtend = new SqlCommand(@"
                SELECT COUNT(1) FROM TicketChamadoD
                WHERE CodTicketChamadoC = @CodTicket AND CodEmp = @CodEmp
                  AND ISNULL(EnvioCliente, 'N')   = 'N'
                  AND ISNULL(MensagemExcluida,'N') = 'N'
                  AND ISNULL(StatusWhatsApp, '') NOT IN
                      ('saudacao_auto','aguarde_auto','ia_processing','pending')
                  AND UPPER(ISNULL(Usuario,'')) NOT IN
                      ('WHATSAPP','CLIENTE','IA','EVOLUTTECH','BOT','SISTEMA')", con))
            {
                AddCodEmp(cmdAtend, codEmp);
                cmdAtend.Parameters.AddWithValue("@CodTicket", codTicket);
                if (Convert.ToInt32(await cmdAtend.ExecuteScalarAsync()) > 0)
                    return;
            }

            var msg = string.IsNullOrWhiteSpace(nomeCliente)
                ? "Pode aguardar um momento? Em instantes um de nossos atendentes irá te ajudar. 😊"
                : $"{nomeCliente}, pode aguardar um momento? Em instantes um de nossos atendentes irá te ajudar. 😊";

            await SalvarMensagemAutomaticaAsync(con, codTicket, msg, "aguarde_auto", codEmp);
        }

        /// <summary>
        /// Busca o nome do cliente vinculado ao ticket.
        /// Tenta primeiro pela tabela Cliente, depois pelo UsuarioAbertura do ticket.
        /// </summary>
        private async Task<string?> BuscarNomeClienteDoTicketAsync(SqlConnection con, int codTicket, int codEmp)
        {
            // 1. Pelo CodCliente → tabela Cliente
            using (var cmd = new SqlCommand(@"
                SELECT ISNULL(NULLIF(LTRIM(RTRIM(C.Apelido)),''), LTRIM(RTRIM(C.Nome)))
                FROM TicketChamadoC T
                INNER JOIN Cliente C ON C.Codigo = T.CodCliente AND C.CodEmp = T.CodEmp
                WHERE T.Codigo = @CodTicket
                  AND T.CodEmp = @CodEmp
                  AND T.CodCliente > 0", con))
            {
                AddCodEmp(cmd, codEmp);
                cmd.Parameters.AddWithValue("@CodTicket", codTicket);
                var r = await cmd.ExecuteScalarAsync();
                var nome = r?.ToString()?.Trim();
                if (!string.IsNullOrWhiteSpace(nome)) return nome;
            }

            // 2. Fallback: UsuarioAbertura do ticket
            using (var cmd2 = new SqlCommand(@"
                SELECT LTRIM(RTRIM(ISNULL(UsuarioAbertura,'')))
                FROM TicketChamadoC WHERE Codigo = @CodTicket AND CodEmp = @CodEmp", con))
            {
                AddCodEmp(cmd2, codEmp);
                cmd2.Parameters.AddWithValue("@CodTicket", codTicket);
                var r = await cmd2.ExecuteScalarAsync();
                var nome = r?.ToString()?.Trim();
                if (!string.IsNullOrWhiteSpace(nome)
                    && !_usuariosAutomaticos.Contains(nome))
                    return nome;
            }

            return null;
        }

        /// <summary>
        /// Atualiza o registro de trava (ia_processing) com a mensagem real.
        /// Se a trava não existir mais (expirou), insere diretamente.
        /// StatusWhatsApp customizado evita que apareça como 'pending' no histórico.
        /// </summary>
        private async Task SalvarMensagemAutomaticaAsync(
            SqlConnection con,
            int codTicket,
            string mensagem,
            string statusWhatsApp,
            int codEmp)
        {
            // Tenta atualizar a trava existente
            using (var cmdUpd = new SqlCommand(@"
                UPDATE TicketChamadoD
                SET Anotacao       = @Mensagem,
                    DataHora       = GETDATE(),
                    StatusWhatsApp = @Status,
                    MensagemExcluida = 'N'
                WHERE Codigo = (
                    SELECT TOP 1 Codigo FROM TicketChamadoD
                    WHERE CodTicketChamadoC = @CodTicket AND CodEmp = @CodEmp
                      AND ISNULL(StatusWhatsApp,'') = 'ia_processing'
                    ORDER BY DataHora DESC, Codigo DESC
                )", con))
            {
                AddCodEmp(cmdUpd, codEmp);
                cmdUpd.Parameters.AddWithValue("@CodTicket", codTicket);
                cmdUpd.Parameters.AddWithValue("@Mensagem", mensagem);
                cmdUpd.Parameters.AddWithValue("@Status", statusWhatsApp);

                if (await cmdUpd.ExecuteNonQueryAsync() > 0)
                    return; // atualizou a trava → pronto
            }

            // Nenhuma trava ativa: insere diretamente
            using var cmdIns = new SqlCommand(@"
                INSERT INTO TicketChamadoD
                (CodEmp, 
                    CodTicketChamadoC, Anotacao, DataHora, Usuario,
                    EnvioCliente, LidoCliente, LidoSuporte,
                    StatusWhatsApp, MensagemExcluida
                )
                VALUES
                (
                    @CodEmp, @CodTicket, @Mensagem, GETDATE(), 'EvolutTech',
                    'N', 'N', 'S',
                    @Status, 'N'
                )", con);

            AddCodEmp(cmdIns, codEmp);
            cmdIns.Parameters.AddWithValue("@CodTicket", codTicket);
            cmdIns.Parameters.AddWithValue("@Mensagem", mensagem);
            cmdIns.Parameters.AddWithValue("@Status", statusWhatsApp);

            await cmdIns.ExecuteNonQueryAsync();
        }

        // ── Conjuntos de constantes ───────────────────────────────────────────

        private static readonly HashSet<string> _usuariosAutomaticos =
            new(StringComparer.OrdinalIgnoreCase)
            {
                "WHATSAPP", "CLIENTE", "IA", "EVOLUTTECH",
                "BOT", "SISTEMA", "NOVO"
            };

        private static readonly string[] _termosBloqueadosSaudacao =
        {
            "como posso ajudar", "em que posso ajudar", "posso ajudar",
            "como posso te ajudar", "em que posso te ajudar",
            "qual é o problema", "qual o problema",
            "o que aconteceu", "o que precisa",
            "qual a sua dúvida", "qual a dúvida",
            "me diga", "pode me dizer",
            "em que posso ser útil", "como posso ser útil"
        };

        // ─────────────────────────────────────────────────────────────────────

        private string NormalizarTelefone(string telefone)
        {
            return TelefoneBR.Normalizar(telefone);
        }

        /// <summary>
        /// Gera todas as variantes plausíveis do número para comparação:
        /// com/sem 55, com/sem 9º dígito. Cobre divergências entre cadastro e WhatsApp.
        /// </summary>
        private static List<string> GerarVariantesTelefone(string telefoneNormalizado)
        {
            return TelefoneBR.GerarVariantes(telefoneNormalizado);
        }

        private static DateTime ObterHoraBrasil()
        {
            try
            {
                var tz = TimeZoneInfo.FindSystemTimeZoneById("E. South America Standard Time");
                return TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, tz);
            }
            catch
            {
                return DateTime.Now;
            }
        }

        // ═══════════════════════════════════════════════════════════════════════
        // DEMAIS MÉTODOS (sem alteração)
        // ═══════════════════════════════════════════════════════════════════════

        public async Task<List<ClienteModel>> BuscarClientesAsync(string termo)
        {
            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();

            var termoLimpo = (termo ?? "").Trim();

            var cmd = new SqlCommand(@"
        SELECT TOP 15
            Codigo,
            ISNULL(NULLIF(LTRIM(RTRIM(Apelido)),''), ISNULL(Nome,'')) AS NomeExibicao
        FROM Cliente
        WHERE CodEmp = @CodEmp
          AND (
                Nome LIKE @Busca
                OR Apelido LIKE @Busca
                OR CAST(Codigo AS VARCHAR(20)) = @Termo
          )
        ORDER BY
            CASE WHEN ISNULL(ClienteMensalista,'N') = 'S' THEN 0 ELSE 1 END,
            ISNULL(NULLIF(LTRIM(RTRIM(Apelido)),''), ISNULL(Nome,''))", conn);

            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@Busca", "%" + termoLimpo + "%");
            cmd.Parameters.AddWithValue("@Termo", termoLimpo);

            var resultado = new List<ClienteModel>();

            using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                resultado.Add(new ClienteModel
                {
                    Codigo = reader.GetInt32(0),
                    Nome = reader.IsDBNull(1) ? "" : reader.GetString(1)
                });
            }

            return resultado;
        }

        public async Task<TicketChamadoCModel?> BuscarChamadoAsync(int id)
        {
            using var con = new SqlConnection(_conn);
            await con.OpenAsync();

            var sql = @"
SELECT T.Codigo, T.Status, T.CodSetor, ISNULL(T.CodCategoria,0),
       T.DataAbertura, T.DataHoraAbertura,
       T.Usuario, T.UsuarioUltimaGravacao, T.DataHoraUltimaGravacao,
       T.CodCliente, T.Assunto, T.CodSituacao, T.Novo,
       ISNULL(T.Versao,''), ISNULL(T.CodTipo,1),
       ISNULL(T.Prioridade,2), ISNULL(T.TelefoneWhatsApp,''),
              COALESCE(NULLIF(LTRIM(RTRIM(T.ObservacaoCliente)), ''),
                (SELECT TOP 1 X.ObservacaoCliente
                 FROM TicketChamadoC X
                 WHERE X.CodEmp = T.CodEmp
                   AND X.CodCliente = T.CodCliente
                   AND ISNULL(T.CodCliente, 0) > 0
                   AND NULLIF(LTRIM(RTRIM(X.ObservacaoCliente)), '') IS NOT NULL
                 ORDER BY X.DataHoraUltimaGravacao DESC, X.Codigo DESC),
                '') AS ObservacaoCliente,
       ISNULL(T.AssuntoSugerido,'') AS AssuntoSugerido,
       ISNULL(T.SentimentoCliente,'') AS SentimentoCliente,
       ISNULL(T.SentimentoEmoji,'') AS SentimentoEmoji,
       ISNULL(T.AssuntoSugeridoStatus,'') AS AssuntoSugeridoStatus,
       ISNULL(T.UsuarioAbertura,'') AS UsuarioAbertura,
       T.CodInstanciaWhatsApp,
       F.FotoUrl AS FotoClienteUrl
FROM TicketChamadoC T
LEFT JOIN ClienteWhatsAppFoto F
       ON F.CodEmp = T.CodEmp
      AND F.Telefone = REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(ISNULL(T.TelefoneWhatsApp, ''), '+', ''), ' ', ''), '-', ''), '(', ''), ')', ''), '.', '')
WHERE T.Codigo = @Id AND T.CodEmp = @CodEmp
  AND ISNULL(T.ChatInterno, 'N') <> 'S'";

            using var cmd = new SqlCommand(sql, con);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@Id", id);

            using var rd = await cmd.ExecuteReaderAsync();
            if (await rd.ReadAsync())
            {
                return new TicketChamadoCModel
                {
                    Codigo = rd.IsDBNull(0) ? 0 : rd.GetInt32(0),
                    Status = rd.IsDBNull(1) ? 1 : rd.GetInt32(1),
                    CodSetor = rd.IsDBNull(2) ? 1 : rd.GetInt32(2),
                    CodCategoria = rd.IsDBNull(3) ? null : rd.GetInt32(3),
                    DataAbertura = rd.IsDBNull(4) ? DateTime.Now : rd.GetDateTime(4),
                    DataHoraAbertura = rd.IsDBNull(5) ? DateTime.Now : rd.GetDateTime(5),
                    Usuario = rd.IsDBNull(6) ? "" : rd.GetString(6),
                    UsuarioUltimaGravacao = rd.IsDBNull(7) ? "" : rd.GetString(7),
                    DataHoraUltimaGravacao = rd.IsDBNull(8)
                        ? (rd.IsDBNull(5) ? DateTime.Now : rd.GetDateTime(5))
                        : rd.GetDateTime(8),
                    CodCliente = rd.IsDBNull(9) ? 0 : rd.GetInt32(9),
                    Assunto = rd.IsDBNull(10) ? "" : rd.GetString(10),
                    CodSituacao = rd.IsDBNull(11) ? 1 : rd.GetInt32(11),
                    Novo = rd.IsDBNull(12) ? "N" : rd.GetString(12),
                    Versao = rd.IsDBNull(13) ? "" : rd.GetString(13),
                    CodTipo = rd.IsDBNull(14) ? 1 : rd.GetInt32(14),
                    Prioridade = rd.IsDBNull(15) ? 2 : rd.GetInt32(15),
                    TelefoneWhatsApp = rd.IsDBNull(16) ? "" : rd.GetString(16),
                    ObservacaoCliente = rd.IsDBNull(17) ? "" : rd.GetString(17),
                    AssuntoSugerido = rd.IsDBNull(18) ? "" : rd.GetString(18),
                    SentimentoCliente = rd.IsDBNull(19) ? "" : rd.GetString(19),
                    SentimentoEmoji = rd.IsDBNull(20) ? "" : rd.GetString(20),
                    AssuntoSugeridoStatus = rd.IsDBNull(21) ? "" : rd.GetString(21),
                    UsuarioAbertura = rd.IsDBNull(22) ? "" : rd.GetString(22),
                    CodInstanciaWhatsApp = rd.IsDBNull(23) ? null : (int?)rd.GetInt32(23),
                    FotoClienteUrl = rd.IsDBNull(24) ? null : rd.GetString(24)
                };
            }
            return null;
        }

        public async Task<string> BuscarNomeCliente(int codCliente)
        {
            using var con = new SqlConnection(_conn);
            await con.OpenAsync();
            using var cmd = new SqlCommand(
                "SELECT Apelido FROM Cliente WHERE Codigo = @Cod AND CodEmp = @CodEmp", con);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@Cod", codCliente);
            var result = await cmd.ExecuteScalarAsync();
            return result?.ToString() ?? "Cliente não encontrado";
        }

        /// <summary>
        /// "Impressão digital" do histórico (quantidade + soma de verificação de texto, status ✓✓,
        /// edição, exclusão, agenda e transcrição), sem trazer as mensagens. O ticket aberto usa para
        /// saber se precisa recarregar o histórico (antes recarregava tudo a cada 30 s).
        /// </summary>
        public async Task<string> AssinaturaHistoricoAsync(int codTicket)
        {
            using var con = new SqlConnection(_conn);
            await con.OpenAsync();
            using var cmd = new SqlCommand(@"
SELECT CONVERT(varchar(20), COUNT(1)) + ':' + CONVERT(varchar(20), ISNULL(CHECKSUM_AGG(CHECKSUM(
       Codigo, Anotacao, CaminhoImagem, NovaAgenda, DataHoraAgenda, AgendaResolvida, UltimaNotificacaoAgenda,
       NotificarAgenda, StatusWhatsApp, Alterado, MensagemExcluida, TranscricaoAudio, AudioTranscrito, Interno)), 0))
FROM TicketChamadoD
WHERE CodTicketChamadoC = @Id AND CodEmp = @CodEmp
  AND ISNULL(StatusWhatsApp, '') <> 'ia_processing'", con);
            cmd.Parameters.AddWithValue("@Id", codTicket);
            AddCodEmp(cmd);
            return (await cmd.ExecuteScalarAsync())?.ToString() ?? "";
        }

        public async Task<List<TicketChamadoDModel>> BuscarHistoricoAsync(int id)
        {
            var lista = new List<TicketChamadoDModel>();

            using var con = new SqlConnection(_conn);
            await con.OpenAsync();

            var sql = @"
SELECT
    Codigo, CodTicketChamadoC, Anotacao, DataHora, Usuario,
    CaminhoImagem,
    CASE WHEN Imagem IS NOT NULL THEN 1 ELSE 0 END AS TemImagem,
    NomeImagem, EnvioCliente,
    ISNULL(NovaAgenda, 'N'), DataHoraAgenda,
    ISNULL(AgendaResolvida, 'N'), UltimaNotificacaoAgenda,
    ISNULL(NotificarAgenda, 'S'),
    CASE WHEN Audio IS NOT NULL THEN 1 ELSE 0 END AS TemAudio,
    AudioMimeType, AudioFileName,
    ISNULL(StatusWhatsApp, ''),
    ISNULL(Alterado, 'N'),
    ISNULL(MensagemExcluida, 'N'),
    TranscricaoAudio,
    ISNULL(AudioTranscrito, 'N') AS AudioTranscrito,
    CASE WHEN Video IS NOT NULL THEN 1 ELSE 0 END AS TemVideo,
    VideoMimeType, VideoFileName,
    ISNULL(CodMensagemRespondida, 0) AS CodMensagemRespondida,
    ISNULL(TextoMensagemRespondida, '') AS TextoMensagemRespondida,
    ISNULL(UsuarioMensagemRespondida, '') AS UsuarioMensagemRespondida,
    ISNULL(Interno, 'N') AS Interno,
    ISNULL(ReacaoCliente, '') AS ReacaoCliente
FROM TicketChamadoD
WHERE CodTicketChamadoC = @Id AND CodEmp = @CodEmp
  AND ISNULL(StatusWhatsApp, '') <> 'ia_processing'
ORDER BY DataHora DESC";

            using var cmd = new SqlCommand(sql, con);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@Id", id);

            using var rd = await cmd.ExecuteReaderAsync();

            while (await rd.ReadAsync())
            {
                var codigo = rd.GetInt32(0);
                var caminhoImagem = rd.IsDBNull(5) ? null : rd.GetString(5);
                var temImagem = rd.GetInt32(6) == 1;
                var nomeImagem = rd.IsDBNull(7) ? null : rd.GetString(7);
                var envioCliente = rd.IsDBNull(8) ? null : rd.GetString(8);

                if (temImagem && string.IsNullOrWhiteSpace(nomeImagem))
                    nomeImagem = "imagem-whatsapp.jpg";

                var temAudio = rd.GetInt32(14) == 1;
                var audioMimeType = rd.IsDBNull(15) ? null : rd.GetString(15);
                var audioFileName = rd.IsDBNull(16) ? null : rd.GetString(16);
                var statusWhats = rd.IsDBNull(17) ? "" : rd.GetString(17);
                var alterado = rd.IsDBNull(18) ? "N" : rd.GetString(18);
                var excluida = rd.IsDBNull(19) ? "N" : rd.GetString(19);

                string? audioUrl = temAudio ? AssinaturaHelp.LinkAudio(codigo) : null;
                string? imagemUrl = temImagem ? AssinaturaHelp.LinkAnexo(codigo) : (temAudio ? null : caminhoImagem);

                var transcricao = rd["TranscricaoAudio"] == DBNull.Value ? "" : rd["TranscricaoAudio"].ToString();
                var audioTranscrito = rd["AudioTranscrito"] == DBNull.Value ? "N" : rd["AudioTranscrito"].ToString();
                var temVideoRaw = rd["TemVideo"];
                var temVideo = temVideoRaw != DBNull.Value && Convert.ToInt32(temVideoRaw) == 1;
                var videoMimeType = rd["VideoMimeType"]?.ToString() ?? "";
                var videoFileName = rd["VideoFileName"]?.ToString() ?? "";
                var videoUrl = temVideo ? AssinaturaHelp.LinkVideo(codigo) : "";

                lista.Add(new TicketChamadoDModel
                {
                    Codigo = rd.GetInt32(0),
                    CodTicketChamadoC = rd.GetInt32(1),
                    Anotacao = rd.GetString(2),
                    DataHora = rd.GetDateTime(3),
                    Usuario = rd.GetString(4),
                    CaminhoImagem = imagemUrl,
                    NomeImagem = nomeImagem,
                    NovaAgenda = rd.IsDBNull(9) ? "N" : rd.GetString(9),
                    DataHoraAgenda = rd.IsDBNull(10) ? null : rd.GetDateTime(10),
                    AgendaResolvida = rd.IsDBNull(11) ? "N" : rd.GetString(11),
                    UltimaNotificacaoAgenda = rd.IsDBNull(12) ? null : rd.GetDateTime(12),
                    NotificarAgenda = rd.IsDBNull(13) ? "S" : rd.GetString(13),
                    AudioUrl = audioUrl,
                    AudioMimeType = audioMimeType,
                    AudioFileName = audioFileName,
                    StatusEnvioWhatsApp = statusWhats,
                    MensagemExcluida = excluida,
                    Alterado = alterado,
                    EnvioCliente = envioCliente,
                    TranscricaoAudio = transcricao,
                    AudioTranscrito = audioTranscrito,
                    VideoUrl = videoUrl,
                    VideoMimeType = videoMimeType,
                    VideoFileName = videoFileName,
                    CodMensagemRespondida = rd["CodMensagemRespondida"] == DBNull.Value || (int)rd["CodMensagemRespondida"] == 0
                        ? null : (int?)rd["CodMensagemRespondida"],
                    TextoMensagemRespondida = rd["TextoMensagemRespondida"]?.ToString(),
                    UsuarioMensagemRespondida = rd["UsuarioMensagemRespondida"]?.ToString(),
                    Interno = rd["Interno"]?.ToString() ?? "N",
                    ReacaoCliente = rd["ReacaoCliente"]?.ToString() ?? "",
                });
            }

            return lista;
        }

        /// <summary>
        /// Trecho da conversa em volta de uma mensagem de OUTRO ticket (cliente respondeu marcando uma
        /// mensagem de um atendimento anterior). Retorna as mensagens em ordem, com a marcada no meio.
        /// </summary>
        public async Task<TrechoConversa?> BuscarTrechoConversaAsync(int codMensagem, int vizinhos = 6)
        {
            int codTicket; DateTime abertura; string assunto;
            using (var con = new SqlConnection(_conn))
            {
                await con.OpenAsync();
                using var cmd = new SqlCommand(@"
SELECT TOP 1 D.CodTicketChamadoC, ISNULL(C.DataHoraAbertura, D.DataHora), ISNULL(C.Assunto, '')
FROM TicketChamadoD D
INNER JOIN TicketChamadoC C ON C.Codigo = D.CodTicketChamadoC AND C.CodEmp = D.CodEmp
WHERE D.Codigo = @Cod AND D.CodEmp = @CodEmp", con);
                AddCodEmp(cmd);
                cmd.Parameters.AddWithValue("@Cod", codMensagem);
                using var rd = await cmd.ExecuteReaderAsync();
                if (!await rd.ReadAsync()) return null;
                codTicket = rd.GetInt32(0);
                abertura = rd.GetDateTime(1);
                assunto = rd.GetString(2);
            }

            // Reaproveita a mesma leitura do histórico (links de imagem/áudio/vídeo já assinados)
            var todas = (await BuscarHistoricoAsync(codTicket)).OrderBy(m => m.DataHora).ThenBy(m => m.Codigo).ToList();
            var pos = todas.FindIndex(m => m.Codigo == codMensagem);
            if (pos < 0) return null;
            var inicio = Math.Max(0, pos - vizinhos);
            var fim = Math.Min(todas.Count, pos + vizinhos + 1);
            return new TrechoConversa(codTicket, abertura, assunto, codMensagem,
                todas.GetRange(inicio, fim - inicio), inicio > 0, fim < todas.Count);
        }

        public sealed record TrechoConversa(int CodTicket, DateTime Abertura, string Assunto,
            int CodMensagem, List<TicketChamadoDModel> Mensagens, bool TemAntes, bool TemDepois);

        public async Task<List<TicketChamadoDModel>> BuscarHistoricoNovasAsync(int id, int ultimoCodigo)
        {
            var lista = new List<TicketChamadoDModel>();

            using var con = new SqlConnection(_conn);
            await con.OpenAsync();

            var sql = @"
SELECT
    Codigo, CodTicketChamadoC, Anotacao, DataHora, Usuario,
    CaminhoImagem,
    CASE WHEN Imagem IS NOT NULL THEN 1 ELSE 0 END AS TemImagem,
    NomeImagem, EnvioCliente,
    ISNULL(NovaAgenda, 'N'), DataHoraAgenda,
    ISNULL(AgendaResolvida, 'N'), UltimaNotificacaoAgenda,
    ISNULL(NotificarAgenda, 'S'),
    CASE WHEN Audio IS NOT NULL THEN 1 ELSE 0 END AS TemAudio,
    AudioMimeType, AudioFileName,
    ISNULL(StatusWhatsApp, ''),
    ISNULL(Alterado, 'N'),
    ISNULL(MensagemExcluida, 'N'),
    TranscricaoAudio,
    ISNULL(AudioTranscrito, 'N') AS AudioTranscrito,
    CASE WHEN Video IS NOT NULL THEN 1 ELSE 0 END AS TemVideo,
    VideoMimeType, VideoFileName,
    ISNULL(CodMensagemRespondida, 0) AS CodMensagemRespondida,
    ISNULL(TextoMensagemRespondida, '') AS TextoMensagemRespondida,
    ISNULL(UsuarioMensagemRespondida, '') AS UsuarioMensagemRespondida,
    ISNULL(Interno, 'N') AS Interno,
    ISNULL(ReacaoCliente, '') AS ReacaoCliente
FROM TicketChamadoD
WHERE CodTicketChamadoC = @Id AND CodEmp = @CodEmp
  AND Codigo > @UltimoCodigo
  AND ISNULL(StatusWhatsApp, '') <> 'ia_processing'
ORDER BY DataHora DESC";

            using var cmd = new SqlCommand(sql, con);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@Id", id);
            cmd.Parameters.AddWithValue("@UltimoCodigo", ultimoCodigo);

            using var rd = await cmd.ExecuteReaderAsync();

            while (await rd.ReadAsync())
            {
                var codigo = rd.GetInt32(0);
                var caminhoImagem = rd.IsDBNull(5) ? null : rd.GetString(5);
                var temImagem = rd.GetInt32(6) == 1;
                var nomeImagem = rd.IsDBNull(7) ? null : rd.GetString(7);
                var envioCliente = rd.IsDBNull(8) ? null : rd.GetString(8);

                if (temImagem && string.IsNullOrWhiteSpace(nomeImagem))
                    nomeImagem = "imagem-whatsapp.jpg";

                var temAudio = rd.GetInt32(14) == 1;
                var audioMimeType = rd.IsDBNull(15) ? null : rd.GetString(15);
                var audioFileName = rd.IsDBNull(16) ? null : rd.GetString(16);
                var statusWhats = rd.IsDBNull(17) ? "" : rd.GetString(17);
                var alterado = rd.IsDBNull(18) ? "N" : rd.GetString(18);
                var excluida = rd.IsDBNull(19) ? "N" : rd.GetString(19);

                string? audioUrl = temAudio ? AssinaturaHelp.LinkAudio(codigo) : null;
                string? imagemUrl = temImagem ? AssinaturaHelp.LinkAnexo(codigo) : (temAudio ? null : caminhoImagem);

                var transcricao = rd["TranscricaoAudio"] == DBNull.Value ? "" : rd["TranscricaoAudio"].ToString();
                var audioTranscrito = rd["AudioTranscrito"] == DBNull.Value ? "N" : rd["AudioTranscrito"].ToString();
                var temVideoRaw = rd["TemVideo"];
                var temVideo = temVideoRaw != DBNull.Value && Convert.ToInt32(temVideoRaw) == 1;
                var videoMimeType = rd["VideoMimeType"]?.ToString() ?? "";
                var videoFileName = rd["VideoFileName"]?.ToString() ?? "";
                var videoUrl = temVideo ? AssinaturaHelp.LinkVideo(codigo) : "";

                lista.Add(new TicketChamadoDModel
                {
                    Codigo = rd.GetInt32(0),
                    CodTicketChamadoC = rd.GetInt32(1),
                    Anotacao = rd.GetString(2),
                    DataHora = rd.GetDateTime(3),
                    Usuario = rd.GetString(4),
                    CaminhoImagem = imagemUrl,
                    NomeImagem = nomeImagem,
                    NovaAgenda = rd.IsDBNull(9) ? "N" : rd.GetString(9),
                    DataHoraAgenda = rd.IsDBNull(10) ? null : rd.GetDateTime(10),
                    AgendaResolvida = rd.IsDBNull(11) ? "N" : rd.GetString(11),
                    UltimaNotificacaoAgenda = rd.IsDBNull(12) ? null : rd.GetDateTime(12),
                    NotificarAgenda = rd.IsDBNull(13) ? "S" : rd.GetString(13),
                    AudioUrl = audioUrl,
                    AudioMimeType = audioMimeType,
                    AudioFileName = audioFileName,
                    StatusEnvioWhatsApp = statusWhats,
                    MensagemExcluida = excluida,
                    Alterado = alterado,
                    EnvioCliente = envioCliente,
                    TranscricaoAudio = transcricao,
                    AudioTranscrito = audioTranscrito,
                    VideoUrl = videoUrl,
                    VideoMimeType = videoMimeType,
                    VideoFileName = videoFileName,
                    CodMensagemRespondida = rd["CodMensagemRespondida"] == DBNull.Value || (int)rd["CodMensagemRespondida"] == 0
                        ? null : (int?)rd["CodMensagemRespondida"],
                    TextoMensagemRespondida = rd["TextoMensagemRespondida"]?.ToString(),
                    UsuarioMensagemRespondida = rd["UsuarioMensagemRespondida"]?.ToString(),
                    Interno = rd["Interno"]?.ToString() ?? "N",
                    ReacaoCliente = rd["ReacaoCliente"]?.ToString() ?? "",
                });
            }

            return lista;
        }

        public async Task<Dictionary<int, string>> BuscarStatusWhatsAppAsync(int id)
        {
            var mapa = new Dictionary<int, string>();

            using var con = new SqlConnection(_conn);
            await con.OpenAsync();

            var sql = @"
    SELECT Codigo, ISNULL(StatusWhatsApp, '')
    FROM TicketChamadoD
    WHERE CodTicketChamadoC = @Id AND CodEmp = @CodEmp
      AND ISNULL(StatusWhatsApp, '') <> 'ia_processing'
      AND ISNULL(EnvioCliente, 'N') = 'N'";  // só mensagens NOSSAS têm status de entrega

            using var cmd = new SqlCommand(sql, con);
            AddCodEmp(cmd);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@Id", id);

            using var rd = await cmd.ExecuteReaderAsync();
            while (await rd.ReadAsync())
                mapa[rd.GetInt32(0)] = rd.IsDBNull(1) ? "" : rd.GetString(1);

            return mapa;
        }

        public async Task<string> BuscarTelefoneCliente(int codCliente)
        {
            using var con = new SqlConnection(_conn);
            await con.OpenAsync();
            using var cmd = new SqlCommand(
                "SELECT Celular FROM Cliente WHERE Codigo = @Cod AND CodEmp = @CodEmp", con);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@Cod", codCliente);
            var result = await cmd.ExecuteScalarAsync();
            return result?.ToString() ?? "Cliente não encontrado";
        }

        public async Task<List<AcessoRemotoModel>> ListarAcessosRemotosClienteAsync(int codCliente)
        {
            var lista = new List<AcessoRemotoModel>();

            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();

            var sql = @"
SELECT Codigo, CodCliente, NomeComputador, CodigoAcesso
FROM ClienteAcessoRemoto
WHERE CodCliente = @CodCliente AND CodEmp = @CodEmp
ORDER BY NomeComputador";

            using var cmd = new SqlCommand(sql, conn);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@CodCliente", codCliente);

            using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                lista.Add(new AcessoRemotoModel
                {
                    Codigo = reader.GetInt32(reader.GetOrdinal("Codigo")),
                    CodCliente = reader.GetInt32(reader.GetOrdinal("CodCliente")),
                    NomeComputador = reader["NomeComputador"]?.ToString() ?? "",
                    CodigoAcesso = reader["CodigoAcesso"]?.ToString() ?? ""
                });
            }

            return lista;
        }

        public async Task SalvarAcessoRemotoAsync(AcessoRemotoModel acesso)
        {
            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();

            if (acesso.Codigo == 0)
            {
                var sql = @"
            INSERT INTO ClienteAcessoRemoto
                (CodEmp, CodCliente, NomeComputador, CodigoAcesso)
            VALUES
                (@CodEmp, @CodCliente, @NomeComputador, @CodigoAcesso)";

                using var cmd = new SqlCommand(sql, conn);
                AddCodEmp(cmd);
                AddCodEmp(cmd);
                cmd.Parameters.AddWithValue("@CodCliente", acesso.CodCliente);
                AddCodEmp(cmd);
                cmd.Parameters.AddWithValue("@NomeComputador", acesso.NomeComputador);
                AddCodEmp(cmd);
                cmd.Parameters.AddWithValue("@CodigoAcesso", acesso.CodigoAcesso);

                await cmd.ExecuteNonQueryAsync();
            }
            else
            {
                var sql = @"
            UPDATE ClienteAcessoRemoto
            SET NomeComputador = @NomeComputador,
                CodigoAcesso = @CodigoAcesso
            WHERE Codigo = @Codigo AND CodEmp = @CodEmp
              AND CodCliente = @CodCliente";

                using var cmd = new SqlCommand(sql, conn);
                AddCodEmp(cmd);
                AddCodEmp(cmd);
                cmd.Parameters.AddWithValue("@Codigo", acesso.Codigo);
                AddCodEmp(cmd);
                cmd.Parameters.AddWithValue("@CodCliente", acesso.CodCliente);
                AddCodEmp(cmd);
                cmd.Parameters.AddWithValue("@NomeComputador", acesso.NomeComputador);
                AddCodEmp(cmd);
                cmd.Parameters.AddWithValue("@CodigoAcesso", acesso.CodigoAcesso);

                await cmd.ExecuteNonQueryAsync();
            }
        }

        public async Task ExcluirAcessoRemotoAsync(int codigo, int codCliente)
        {
            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();

            var sql = @"
        DELETE FROM ClienteAcessoRemoto
        WHERE Codigo = @Codigo AND CodEmp = @CodEmp
          AND CodCliente = @CodCliente";

            using var cmd = new SqlCommand(sql, conn);
            AddCodEmp(cmd);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@Codigo", codigo);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@CodCliente", codCliente);

            await cmd.ExecuteNonQueryAsync();
        }

        public async Task<(bool Sucesso, string Mensagem)> SalvarAlteracoesAsync(
    TicketChamadoCModel ticket,
    string anotacao,
    string usuarioQueSalvou,
    IBrowserFile? imagem = null,
    byte[]? videoBytes = null,
    string? videoMimeType = null,
    string? videoFileName = null,
    byte[]? audioBytes = null,
    string? audioMimeType = null,
    string? audioFileName = null,
    bool criarAgenda = false,
    DateTime? dataHoraAgenda = null,
    bool notificarAgenda = true,
    TicketChamadoDModel? mensagemRespondida = null,
    bool mensagemInterna = false,
    Func<Task<string>>? mensagemLinkVideo = null)
        {
            // Áudio para o WhatsApp tem que ser OGG/Opus de verdade (WebM/MP4 "disfarçado" de OGG não abre no celular)
            if (audioBytes != null && audioBytes.Length > 0 && !AudioWhatsApp.EhOggOpus(audioBytes))
                return (false, AudioWhatsApp.MensagemFormatoInvalido);

            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();

            string usuario = (usuarioQueSalvou ?? "").Trim().ToUpper();

            string assuntoAnterior = "";
            using (var cmdGet = new SqlCommand("SELECT Assunto FROM TicketChamadoC WHERE Codigo = @id AND CodEmp = @CodEmp", conn))
            {
                AddCodEmp(cmdGet);
                cmdGet.Parameters.AddWithValue("@id", ticket.Codigo);
                assuntoAnterior = (string?)await cmdGet.ExecuteScalarAsync() ?? "";
            }
            var responsavelAnterior = await ResponsavelAtualAsync(conn, ticket.Codigo);

            using (var cmdUpdate = new SqlCommand(@"
UPDATE TicketChamadoC
SET
    CodCliente = @CodCliente,
    Assunto = @Assunto,
    CodSituacao = @Situacao,
    CodSetor = @CodSetor,
    CodTipo = @CodTipo,
    Prioridade = @Prioridade,
    DataHoraTransferencia = CASE
        WHEN UPPER(LTRIM(RTRIM(ISNULL(Usuario, '')))) <> UPPER(LTRIM(RTRIM(ISNULL(@Usuario, ''))))
        THEN GETDATE() ELSE DataHoraTransferencia END,
    Usuario = @Usuario,
    Versao = @Versao,
    ObservacaoCliente = @ObservacaoCliente,
    UsuarioUltimaGravacao = @UsuarioQueSalvou,
    DataHoraUltimaGravacao = GETDATE(),
    Novo = CASE
        WHEN UPPER(@UsuarioQueSalvou) = UPPER(@Usuario) THEN 'N'
        WHEN UPPER(@UsuarioQueSalvou) NOT IN ('WHATSAPP','CLIENTE','BOT','SISTEMA','NOVO')
         AND UPPER(@Usuario) NOT IN ('WHATSAPP','CLIENTE','BOT','SISTEMA','NOVO')
         AND UPPER(@UsuarioQueSalvou) <> UPPER(@Usuario) THEN 'S'
        ELSE 'S'
    END
WHERE Codigo = @Id AND CodEmp = @CodEmp", conn))
            {
                AddCodEmp(cmdUpdate);
                cmdUpdate.Parameters.AddWithValue("@Assunto", ticket.Assunto ?? "");
                AddCodEmp(cmdUpdate);
                cmdUpdate.Parameters.AddWithValue("@Situacao", ticket.CodSituacao);
                AddCodEmp(cmdUpdate);
                cmdUpdate.Parameters.AddWithValue("@Versao", ticket.Versao ?? "");
                AddCodEmp(cmdUpdate);
                cmdUpdate.Parameters.AddWithValue("@CodSetor", ticket.CodSetor);
                AddCodEmp(cmdUpdate);
                cmdUpdate.Parameters.AddWithValue("@Usuario", ticket.Usuario ?? "");
                AddCodEmp(cmdUpdate);
                cmdUpdate.Parameters.AddWithValue("@CodTipo", ticket.CodTipo);
                AddCodEmp(cmdUpdate);
                cmdUpdate.Parameters.AddWithValue("@Prioridade", ticket.Prioridade <= 0 ? 2 : ticket.Prioridade);
                AddCodEmp(cmdUpdate);
                cmdUpdate.Parameters.AddWithValue("@UsuarioQueSalvou", usuario);
                AddCodEmp(cmdUpdate);
                cmdUpdate.Parameters.AddWithValue("@Id", ticket.Codigo);
                AddCodEmp(cmdUpdate);
                cmdUpdate.Parameters.AddWithValue("@CodCliente", ticket.CodCliente);
                AddCodEmp(cmdUpdate);
                cmdUpdate.Parameters.AddWithValue("@ObservacaoCliente", ticket.ObservacaoCliente ?? "");
                await cmdUpdate.ExecuteNonQueryAsync();
                await PropagarObservacaoClienteAsync(ticket.CodCliente, ticket.ObservacaoCliente);
            }

            // Transferiu para outro atendente: a IA deixa um resumo da conversa como nota interna (segundo plano)
            _resumoTransf.TalvezResumir(ticket.Codigo, CodEmpAtual, responsavelAnterior, ticket.Usuario, usuario, ticket.CodSituacao);

            byte[]? imagemBytes = null;
            string? nomeImagem = null;

            if (imagem != null)
            {
                await using var stream = imagem.OpenReadStream(10 * 1024 * 1024);
                using var ms = new MemoryStream();
                await stream.CopyToAsync(ms);
                imagemBytes = ms.ToArray();
                nomeImagem = imagem.Name;
            }

            if (videoBytes != null && videoBytes.Length > 0)
            {
                videoMimeType ??= "video/webm";
                videoFileName ??= "gravacao_tela.webm";
            }

            if (audioBytes != null && audioBytes.Length > 0)
            {
                audioMimeType = "audio/ogg; codecs=opus";
                audioFileName ??= "audio_ticket.ogg";
            }

            var temImagem = imagemBytes != null && imagemBytes.Length > 0 && !string.IsNullOrWhiteSpace(nomeImagem);
            var temVideo = videoBytes != null && videoBytes.Length > 0 && !string.IsNullOrWhiteSpace(videoFileName);
            var temAudio = audioBytes != null && audioBytes.Length > 0 && !string.IsNullOrWhiteSpace(audioFileName);
            var temAnotacao = !string.IsNullOrWhiteSpace(anotacao);

            // variáveis WhatsApp reutilizadas nos dois INSERTs
            var telefoneWhats = await ObterJidDestinoAsync(conn, ticket.Codigo, ticket.TelefoneWhatsApp);
            var codInstanciaWhats = ticket.CodInstanciaWhatsApp ?? 0;
            var deveEnviarWhatsApp = !string.IsNullOrWhiteSpace(telefoneWhats)
                                     && ticket.CodSituacao != 3;

            if (criarAgenda && dataHoraAgenda.HasValue)
            {
                var conflito = await VerificarConflitoAgendaTicketAsync(ticket.Usuario ?? "", dataHoraAgenda.Value);
                if (conflito.TemConflito)
                    return (false, conflito.Mensagem);
            }

            var mensagens = new List<string>();

            // Alteração de assunto: nunca vai para o cliente
            if (!string.Equals(assuntoAnterior, ticket.Assunto ?? "", StringComparison.Ordinal))
                mensagens.Add($"Assunto alterado de \"{assuntoAnterior}\" para \"{ticket.Assunto}\"");

            if (temAnotacao)
                mensagens.Add(anotacao.Trim());
            else if (criarAgenda && dataHoraAgenda.HasValue)
                mensagens.Add("📅 Agenda criada para este ticket.");
            // Só mídia (sem texto): não grava linha de texto vazia — a mídia é gravada logo abaixo

            // Vídeo grande demais para o WhatsApp: o cliente recebe uma mensagem com o link para assistir
            // (gerada pela tela, que guarda o vídeo na biblioteca). O vídeo fica só no histórico, como interno.
            var videoPorLink = false;
            if (temVideo && deveEnviarWhatsApp && !mensagemInterna && mensagemLinkVideo != null)
            {
                mensagens.Add(await mensagemLinkVideo());
                videoPorLink = true;
            }

            foreach (var msg in mensagens)
            {
                var ehLinhaAgenda = criarAgenda && dataHoraAgenda.HasValue &&
                    (temAnotacao ? msg == anotacao.Trim() : msg == "📅 Agenda criada para este ticket.");

                // Alteração de assunto nunca vai para o WhatsApp
                var ehAlteracaoAssunto = msg.StartsWith("Assunto alterado de \"");
                var deveEnviarEssaMensagem = deveEnviarWhatsApp && !ehAlteracaoAssunto && !mensagemInterna;

                using var cmdD = new SqlCommand(@"
INSERT INTO TicketChamadoD
(CodEmp, 
    CodTicketChamadoC, Anotacao, DataHora, Usuario,
    TelefoneWhatsApp, CodInstancia,
    LidoSuporte, EnvioCliente, LidoCliente,
    Imagem, NomeImagem, Video, VideoMimeType, VideoFileName,
    Audio, AudioMimeType, AudioFileName,
    NovaAgenda, DataHoraAgenda, AgendaResolvida,
    UltimaNotificacaoAgenda, NotificarAgenda, StatusWhatsApp,
    CodMensagemRespondida, TextoMensagemRespondida, UsuarioMensagemRespondida,
    Interno
)
VALUES
(
    @CodEmp, @Cod, @Msg, GETDATE(), @Usuario,
    @TelefoneWhatsApp, @CodInstancia,
    'S', 'N', NULL,
    NULL, NULL, NULL, NULL, NULL,
    NULL, NULL, NULL,
    @NovaAgenda, @DataHoraAgenda, @AgendaResolvida,
    NULL, @NotificarAgenda, @StatusWhatsApp,
    @CodMensagemRespondida, @TextoMensagemRespondida, @UsuarioMensagemRespondida,
    @Interno
)", conn);

                AddCodEmp(cmdD);
                cmdD.Parameters.AddWithValue("@Cod", ticket.Codigo);
                AddCodEmp(cmdD);
                cmdD.Parameters.AddWithValue("@Msg", msg);
                AddCodEmp(cmdD);
                cmdD.Parameters.AddWithValue("@Usuario", usuario);
                AddCodEmp(cmdD);
                cmdD.Parameters.AddWithValue("@NovaAgenda", ehLinhaAgenda ? "S" : "N");
                AddCodEmp(cmdD);
                cmdD.Parameters.AddWithValue("@NotificarAgenda", ehLinhaAgenda && notificarAgenda ? "S" : "N");
                AddCodEmp(cmdD);
                cmdD.Parameters.AddWithValue("@AgendaResolvida", "N");
                AddCodEmp(cmdD);
                cmdD.Parameters.Add("@DataHoraAgenda", SqlDbType.DateTime).Value =
                    ehLinhaAgenda ? dataHoraAgenda!.Value : DBNull.Value;

                AddCodEmp(cmdD);
                cmdD.Parameters.Add("@StatusWhatsApp", SqlDbType.VarChar, 50).Value =
                    mensagemInterna ? (object)"interno" : DBNull.Value;
                AddCodEmp(cmdD);
                cmdD.Parameters.Add("@Interno", SqlDbType.Char, 1).Value =
                    mensagemInterna ? "S" : "N";

                AddCodEmp(cmdD);
                cmdD.Parameters.Add("@CodMensagemRespondida", SqlDbType.Int).Value =
                    mensagemRespondida?.Codigo ?? (object)DBNull.Value;
                AddCodEmp(cmdD);
                cmdD.Parameters.AddWithValue("@TextoMensagemRespondida",
                    mensagemRespondida?.Anotacao?.Length > 200
                        ? mensagemRespondida.Anotacao.Substring(0, 200) + "..."
                        : mensagemRespondida?.Anotacao ?? "");
                AddCodEmp(cmdD);
                cmdD.Parameters.AddWithValue("@UsuarioMensagemRespondida",
                    mensagemRespondida?.Usuario ?? "");

                AddCodEmp(cmdD);
                cmdD.Parameters.Add("@TelefoneWhatsApp", SqlDbType.VarChar, 30).Value =
                    deveEnviarEssaMensagem && !string.IsNullOrWhiteSpace(telefoneWhats)
                        ? telefoneWhats : (object)DBNull.Value;

                AddCodEmp(cmdD);
                cmdD.Parameters.Add("@CodInstancia", SqlDbType.Int).Value =
                    deveEnviarEssaMensagem && codInstanciaWhats > 0
                        ? codInstanciaWhats : (object)DBNull.Value;

                await cmdD.ExecuteNonQueryAsync();
            }

            // Vídeo grande demais para o WhatsApp: fica só no histórico (interno); o cliente recebeu o link acima
            if (videoPorLink)
            {
                if (temImagem || temAudio)
                    await InserirMidiaAsync(temImagem, false, temAudio, mensagemInterna, "");
                await InserirMidiaAsync(false, true, false, true, "🎬 Vídeo grande para o WhatsApp: o cliente recebeu o link para assistir.");
            }
            else if (temImagem || temVideo || temAudio)
                await InserirMidiaAsync(temImagem, temVideo, temAudio, mensagemInterna, "");

            async Task InserirMidiaAsync(bool comImagem, bool comVideo, bool comAudio, bool interno, string texto)
            {
                using var cmdMidia = new SqlCommand(@"
INSERT INTO TicketChamadoD
(CodEmp, 
    CodTicketChamadoC, Anotacao, DataHora, Usuario,
    TelefoneWhatsApp, CodInstancia,
    LidoSuporte, EnvioCliente, LidoCliente,
    Imagem, NomeImagem, Video, VideoMimeType, VideoFileName,
    Audio, AudioMimeType, AudioFileName,
    NovaAgenda, DataHoraAgenda, AgendaResolvida,
    UltimaNotificacaoAgenda, NotificarAgenda, StatusWhatsApp,
    Interno
)
VALUES
(
    @CodEmp, @Cod, @Msg, GETDATE(), @Usuario,
    @TelefoneWhatsApp, @CodInstancia,
    'S', 'N', NULL,
    @Imagem, @NomeImagem, @Video, @VideoMimeType, @VideoFileName,
    @Audio, @AudioMimeType, @AudioFileName,
    'N', NULL, 'N',
    NULL, 'N', @StatusWhatsApp,
    @Interno
)", conn);

                AddCodEmp(cmdMidia);
                cmdMidia.Parameters.AddWithValue("@Cod", ticket.Codigo);
                cmdMidia.Parameters.Add("@Msg", SqlDbType.NVarChar, -1).Value = texto;
                AddCodEmp(cmdMidia);
                cmdMidia.Parameters.AddWithValue("@Usuario", usuario);

                // Mídia interna não vai para o cliente (mesma regra do texto)
                var deveEnviarMidia = deveEnviarWhatsApp && !interno;

                AddCodEmp(cmdMidia);
                cmdMidia.Parameters.Add("@TelefoneWhatsApp", SqlDbType.VarChar, 30).Value =
                    deveEnviarMidia && !string.IsNullOrWhiteSpace(telefoneWhats)
                        ? telefoneWhats : (object)DBNull.Value;

                AddCodEmp(cmdMidia);
                cmdMidia.Parameters.Add("@CodInstancia", SqlDbType.Int).Value =
                    deveEnviarMidia && codInstanciaWhats > 0
                        ? codInstanciaWhats : (object)DBNull.Value;

                AddCodEmp(cmdMidia);
                cmdMidia.Parameters.Add("@StatusWhatsApp", SqlDbType.VarChar, 50).Value =
                    interno ? (object)"interno" : DBNull.Value;

                AddCodEmp(cmdMidia);
                cmdMidia.Parameters.Add("@Interno", SqlDbType.Char, 1).Value =
                    interno ? "S" : "N";

                AddCodEmp(cmdMidia);
                cmdMidia.Parameters.Add("@Imagem", SqlDbType.VarBinary, -1).Value = comImagem ? imagemBytes! : DBNull.Value;
                AddCodEmp(cmdMidia);
                cmdMidia.Parameters.Add("@NomeImagem", SqlDbType.NVarChar, 255).Value = comImagem ? nomeImagem! : DBNull.Value;
                AddCodEmp(cmdMidia);
                cmdMidia.Parameters.Add("@Video", SqlDbType.VarBinary, -1).Value = comVideo ? videoBytes! : DBNull.Value;
                AddCodEmp(cmdMidia);
                cmdMidia.Parameters.Add("@VideoMimeType", SqlDbType.VarChar, 200).Value = comVideo ? videoMimeType! : DBNull.Value;
                AddCodEmp(cmdMidia);
                cmdMidia.Parameters.Add("@VideoFileName", SqlDbType.VarChar, 255).Value = comVideo ? videoFileName! : DBNull.Value;
                AddCodEmp(cmdMidia);
                cmdMidia.Parameters.Add("@Audio", SqlDbType.VarBinary, -1).Value = comAudio ? audioBytes! : DBNull.Value;
                AddCodEmp(cmdMidia);
                cmdMidia.Parameters.Add("@AudioMimeType", SqlDbType.VarChar, 200).Value = comAudio ? audioMimeType! : DBNull.Value;
                AddCodEmp(cmdMidia);
                cmdMidia.Parameters.Add("@AudioFileName", SqlDbType.VarChar, 255).Value = comAudio ? audioFileName! : DBNull.Value;

                await cmdMidia.ExecuteNonQueryAsync();
            }

            _monitor.Log(LogCategory.Tickets, LogSeverity.Info,    // ← ADD
    $"Ticket #{ticket.Codigo} salvo por {usuario}");
            return (true, "OK");

        }

        public async Task AlterarSituacaoAsync(int ticketId, int novaSituacao, string usuarioQueAlterou)
        {
            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();

            using var cmd = new SqlCommand(@"
                UPDATE TicketChamadoC
                SET CodSituacao = @situacao,
                    Novo = CASE
                        WHEN @situacao = 6 THEN 'S'
                        WHEN UPPER(Usuario) <> @usuario THEN 'S'
                        ELSE 'N'
                    END,
                    UsuarioUltimaGravacao = @usuario,
                    DataHoraUltimaGravacao = GETDATE()
                WHERE Codigo = @id AND CodEmp = @CodEmp", conn);

            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@situacao", novaSituacao);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@usuario", usuarioQueAlterou.Trim().ToUpper());
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@id", ticketId);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task AprovarTicketAsync(int ticketId, string usuarioQueAprovou)
        {
            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();
            using var tx = conn.BeginTransaction();
            try
            {
                using (var cmd = new SqlCommand(@"
                    UPDATE TicketChamadoC SET CodSituacao=6, Novo='S',
                    UsuarioUltimaGravacao=@Usuario, DataHoraUltimaGravacao=GETDATE()
                    WHERE Codigo=@TicketId
                      AND CodEmp=@CodEmp", conn, tx))
                {
                    AddCodEmp(cmd);
                    cmd.Parameters.AddWithValue("@TicketId", ticketId);
                    AddCodEmp(cmd);
                    cmd.Parameters.AddWithValue("@Usuario", usuarioQueAprovou.Trim().ToUpper());
                    await cmd.ExecuteNonQueryAsync();
                }
                using (var cmdD = new SqlCommand(@"
                    INSERT INTO TicketChamadoD
                    (CodEmp, CodTicketChamadoC,Anotacao,DataHora,Usuario,LidoSuporte,EnvioCliente,LidoCliente)
                    VALUES(@CodEmp,@TicketId,@Anotacao,GETDATE(),@Usuario,'S','N',NULL)", conn, tx))
                {
                    AddCodEmp(cmdD);
                    cmdD.Parameters.AddWithValue("@TicketId", ticketId);
                    AddCodEmp(cmdD);
                    cmdD.Parameters.AddWithValue("@Anotacao", "✅ Ticket aprovado.");
                    AddCodEmp(cmdD);
                    cmdD.Parameters.AddWithValue("@Usuario", usuarioQueAprovou.Trim().ToUpper());
                    await cmdD.ExecuteNonQueryAsync();
                }
                tx.Commit();
            }
            catch { tx.Rollback(); throw; }
        }

        public async Task RecusarTicketAsync(int ticketId, string usuarioQueRecusou, string motivo)
        {
            if (string.IsNullOrWhiteSpace(motivo))
                throw new Exception("Informe o motivo da recusa.");

            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();
            using var tx = conn.BeginTransaction();
            try
            {
                using (var cmd = new SqlCommand(@"
                    UPDATE TicketChamadoC SET CodSituacao=6, Novo='S',
                    UsuarioUltimaGravacao=@Usuario, DataHoraUltimaGravacao=GETDATE()
                    WHERE Codigo=@TicketId
                      AND CodEmp=@CodEmp", conn, tx))
                {
                    AddCodEmp(cmd);
                    cmd.Parameters.AddWithValue("@TicketId", ticketId);
                    AddCodEmp(cmd);
                    cmd.Parameters.AddWithValue("@Usuario", usuarioQueRecusou.Trim().ToUpper());
                    await cmd.ExecuteNonQueryAsync();
                }
                using (var cmdD = new SqlCommand(@"
                    INSERT INTO TicketChamadoD
                    (CodEmp, CodTicketChamadoC,Anotacao,DataHora,Usuario,LidoSuporte,EnvioCliente,LidoCliente)
                    VALUES(@CodEmp,@TicketId,@Anotacao,GETDATE(),@Usuario,'S','N',NULL)", conn, tx))
                {
                    AddCodEmp(cmdD);
                    cmdD.Parameters.AddWithValue("@TicketId", ticketId);
                    AddCodEmp(cmdD);
                    cmdD.Parameters.AddWithValue("@Anotacao", $"❌ Ticket recusado. Motivo: {motivo.Trim()}");
                    AddCodEmp(cmdD);
                    cmdD.Parameters.AddWithValue("@Usuario", usuarioQueRecusou.Trim().ToUpper());
                    await cmdD.ExecuteNonQueryAsync();
                }
                tx.Commit();
            }
            catch { tx.Rollback(); throw; }
        }

        /// <summary>
        /// Ticket aberto deste telefone que já está com o usuário (para a cobrança não abrir ticket repetido).
        /// </summary>
        public async Task<int?> BuscarTicketAbertoDoTelefoneAsync(string telefone, string usuario)
        {
            var tel = NormalizarTelefone(telefone ?? "");
            if (string.IsNullOrWhiteSpace(tel)) return null;
            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();
            using var cmd = new SqlCommand(@"
                SELECT TOP 1 Codigo FROM TicketChamadoC
                WHERE CodEmp = @CodEmp
                  AND TelefoneWhatsApp = @Tel
                  AND ISNULL(CodSituacao, 1) <> 3
                  AND ISNULL(ChatInterno, 'N') <> 'S'
                  AND UPPER(LTRIM(RTRIM(ISNULL(Usuario, '')))) = @Usuario
                ORDER BY Codigo DESC", conn);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@Tel", tel);
            cmd.Parameters.AddWithValue("@Usuario", (usuario ?? "").Trim().ToUpperInvariant());
            var r = await cmd.ExecuteScalarAsync();
            return r == null || r == DBNull.Value ? null : Convert.ToInt32(r);
        }

        /// <summary>
        /// Botão "Conversar" do contato que o cliente compartilhou no WhatsApp.
        /// Se o número já tem ticket aberto, devolve esse ticket. Senão abre um ticket novo para o atendente,
        /// pela mesma conexão de WhatsApp do ticket de origem. O número fica ligado ao cliente que já usa
        /// esse número em outro ticket; se for um número novo, ao cliente do ticket de onde veio o contato.
        /// Abrir o ticket não manda nada ao contato: o atendente escreve a primeira mensagem.
        /// </summary>
        public async Task<(int CodTicket, bool JaExistia)> AbrirTicketParaContatoAsync(
            int codTicketOrigem, string telefone, string nomeContato, string usuario)
        {
            var tel = new string((telefone ?? "").Where(char.IsDigit).ToArray());
            if (tel.Length < 10) throw new InvalidOperationException("O contato não tem um número de WhatsApp válido.");
            if (!tel.StartsWith("55") && tel.Length <= 11) tel = "55" + tel;
            usuario = (usuario ?? "").Trim().ToUpperInvariant();
            if (usuario.Length == 0) throw new InvalidOperationException("Usuário não identificado. Entre novamente no HELP.");
            nomeContato = string.IsNullOrWhiteSpace(nomeContato) ? "Contato" : nomeContato.Trim();
            if (nomeContato.Length > 50) nomeContato = nomeContato[..50];

            var variantes = TelefoneBR.GerarVariantes(tel);
            if (!variantes.Contains(tel)) variantes.Add(tel);

            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();
            using var tx = conn.BeginTransaction();
            try
            {
                string inTel = string.Join(",", variantes.Select((_, i) => "@T" + i));
                void ParamsTel(SqlCommand c) { for (int i = 0; i < variantes.Count; i++) c.Parameters.AddWithValue("@T" + i, variantes[i]); }

                // 1) Já existe conversa aberta com esse número? Usa ela.
                using (var cmdAberto = new SqlCommand($@"
                    SELECT TOP 1 Codigo FROM TicketChamadoC WITH (UPDLOCK, HOLDLOCK)
                    WHERE CodEmp = @CodEmp AND TelefoneWhatsApp IN ({inTel})
                      AND ISNULL(CodSituacao, 1) <> 3 AND ISNULL(ChatInterno, 'N') <> 'S'
                    ORDER BY Codigo DESC", conn, tx))
                {
                    AddCodEmp(cmdAberto); ParamsTel(cmdAberto);
                    var r = await cmdAberto.ExecuteScalarAsync();
                    if (r != null && r != DBNull.Value)
                    {
                        tx.Commit();
                        return (Convert.ToInt32(r), true);
                    }
                }

                // 2) Ticket de origem: cliente e conexão de WhatsApp
                int codClienteOrigem = 0, codInstancia = 0, codSetor = 1;
                string nomeClienteOrigem = "";
                using (var cmdOrigem = new SqlCommand(@"
                    SELECT ISNULL(T.CodCliente, 0), ISNULL(T.CodInstanciaWhatsApp, 0), ISNULL(T.CodSetor, 1),
                           ISNULL(COALESCE(NULLIF(LTRIM(RTRIM(C.Apelido)), ''), C.Nome), '')
                    FROM TicketChamadoC T
                    LEFT JOIN Cliente C ON C.Codigo = T.CodCliente AND C.CodEmp = T.CodEmp
                    WHERE T.Codigo = @Origem AND T.CodEmp = @CodEmp", conn, tx))
                {
                    AddCodEmp(cmdOrigem);
                    cmdOrigem.Parameters.AddWithValue("@Origem", codTicketOrigem);
                    using var rd = await cmdOrigem.ExecuteReaderAsync();
                    if (!await rd.ReadAsync()) throw new InvalidOperationException("Ticket de origem não encontrado.");
                    codClienteOrigem = rd.GetInt32(0);
                    codInstancia = rd.GetInt32(1);
                    codSetor = rd.GetInt32(2);
                    nomeClienteOrigem = rd.GetString(3);
                }
                if (codInstancia <= 0)
                    throw new InvalidOperationException("O ticket de origem não tem conexão de WhatsApp para falar com o contato.");

                // 3) Número já conhecido de outro cliente? Mantém esse cliente. Número novo: cliente do ticket de origem.
                int codCliente = codClienteOrigem;
                using (var cmdConhecido = new SqlCommand($@"
                    SELECT TOP 1 CodCliente FROM TicketChamadoC
                    WHERE CodEmp = @CodEmp AND TelefoneWhatsApp IN ({inTel}) AND ISNULL(CodCliente, 0) > 0
                    ORDER BY Codigo DESC", conn, tx))
                {
                    AddCodEmp(cmdConhecido); ParamsTel(cmdConhecido);
                    var r = await cmdConhecido.ExecuteScalarAsync();
                    if (r != null && r != DBNull.Value) codCliente = Convert.ToInt32(r);
                }

                // 4) Abre o ticket com o atendente que clicou
                int codTicket;
                var assunto = $"[WhatsApp] {nomeContato}" + (nomeClienteOrigem.Length > 0 ? $" (indicado por {nomeClienteOrigem})" : "");
                if (assunto.Length > 150) assunto = assunto[..150];
                using (var cmdNovo = new SqlCommand(@"
                    DECLARE @NovoTicket TABLE (Codigo INT);
                    INSERT INTO TicketChamadoC
                    (CodEmp, Status, CodSetor, CodCategoria, DataAbertura, DataHoraAbertura,
                     Usuario, UsuarioUltimaGravacao, DataHoraUltimaGravacao,
                     CodCliente, TelefoneWhatsApp, Assunto, CodSituacao, Novo, CodTipo, CodInstanciaWhatsApp, UsuarioAbertura)
                    OUTPUT INSERTED.Codigo INTO @NovoTicket
                    VALUES
                    (@CodEmp, 1, @Setor, NULL, CAST(GETDATE() AS DATE), GETDATE(),
                     @Usuario, @Usuario, GETDATE(),
                     @CodCliente, @Telefone, @Assunto, 1, 'N', 5, @CodInstancia, @NomeContato);
                    SELECT Codigo FROM @NovoTicket;", conn, tx))
                {
                    AddCodEmp(cmdNovo);
                    cmdNovo.Parameters.AddWithValue("@Setor", codSetor);
                    cmdNovo.Parameters.AddWithValue("@Usuario", usuario);
                    cmdNovo.Parameters.Add("@CodCliente", SqlDbType.Int).Value = codCliente;
                    cmdNovo.Parameters.AddWithValue("@Telefone", tel);
                    cmdNovo.Parameters.AddWithValue("@Assunto", assunto);
                    cmdNovo.Parameters.AddWithValue("@CodInstancia", codInstancia);
                    cmdNovo.Parameters.AddWithValue("@NomeContato", nomeContato);
                    codTicket = Convert.ToInt32(await cmdNovo.ExecuteScalarAsync());
                }

                // Anotação interna (igual à do ticket aberto pelo WhatsApp): não vai para o contato
                using (var cmdNota = new SqlCommand(@"
                    INSERT INTO TicketChamadoD (CodEmp, CodTicketChamadoC, Anotacao, DataHora, Usuario, CodInstancia)
                    VALUES (@CodEmp, @Cod, @Texto, GETDATE(), 'WHATSAPP', @CodInstancia)", conn, tx))
                {
                    AddCodEmp(cmdNota);
                    cmdNota.Parameters.AddWithValue("@Cod", codTicket);
                    cmdNota.Parameters.Add("@Texto", SqlDbType.NVarChar, -1).Value =
                        $"Contato compartilhado no ticket #{codTicketOrigem}" +
                        (nomeClienteOrigem.Length > 0 ? $" por {nomeClienteOrigem}" : "") +
                        $". Celular WhatsApp: {tel}";
                    cmdNota.Parameters.AddWithValue("@CodInstancia", codInstancia);
                    await cmdNota.ExecuteNonQueryAsync();
                }

                tx.Commit();
                return (codTicket, false);
            }
            catch { try { tx.Rollback(); } catch { } throw; }
        }

        /// <summary>Setor "Financeiro" do cadastro de setores (se não existir, usa o setor 1).</summary>
        public async Task<int> BuscarCodSetorFinanceiroAsync()
        {
            try
            {
                using var conn = new SqlConnection(_conn);
                await conn.OpenAsync();
                using var cmd = new SqlCommand(@"
                    SELECT TOP 1 Codigo FROM TicketSetorCRM
                    WHERE CodEmp = @CodEmp AND ISNULL(Ativo, 'S') = 'S' AND UPPER(Descricao) LIKE 'FINANC%'
                    ORDER BY Ordem, Codigo", conn);
                AddCodEmp(cmd);
                var r = await cmd.ExecuteScalarAsync();
                return r == null || r == DBNull.Value ? 1 : Convert.ToInt32(r);
            }
            catch { return 1; }
        }

        public async Task<int> CriarChamadoComAnexoAsync(
            string assunto, string descricao, int codCliente,
            int codSetor, int codSituacao, int codTipo, int prioridade,
            string usuarioResponsavel, IBrowserFile? arquivo, string usuarioAbertura,
            int? codUsuarioCliente = null, string? usuarioClienteRelacionado = null,
            string envioMassa = "N", bool criarAgenda = false,
            DateTime? dataHoraAgenda = null, bool notificarAgenda = true,
            string? telefoneWhatsApp = null, string? nomeWhatsApp = null)
        {
            byte[]? arquivoBytes = null;
            string? nomeArquivo = null;

            if (arquivo != null)
            {
                var ext = Path.GetExtension(arquivo.Name);
                var extPermitidas = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    ".jpg",".jpeg",".png",".gif",".webp",".bmp",
                    ".pdf",".doc",".docx",".xls",".xlsx",
                    ".txt",".csv",".zip",".rar",".xml",".json",".pfx",".p12"
                };
                if (!extPermitidas.Contains(ext))
                    throw new Exception($"Tipo de arquivo não permitido: {ext}");

                using var stream = arquivo.OpenReadStream(20 * 1024 * 1024);
                using var ms = new MemoryStream();
                await stream.CopyToAsync(ms);
                arquivoBytes = ms.ToArray();
                nomeArquivo = arquivo.Name;
            }

            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();
            using var tx = conn.BeginTransaction();

            try
            {
                var usuarioDestino = (usuarioResponsavel ?? "").Trim().ToUpper();
                var usuarioAbriuSistema = (usuarioAbertura ?? "").Trim().ToUpper();
                var usuarioCliente = (usuarioClienteRelacionado ?? "").Trim().ToUpper();

                if (criarAgenda)
                {
                    if (!dataHoraAgenda.HasValue)
                        throw new Exception("Informe a data/hora da agenda.");

                    using var cmdConflito = new SqlCommand(@"
                        SELECT TOP 1 D.DataHoraAgenda, D.CodTicketChamadoC
                        FROM TicketChamadoD D
                        INNER JOIN TicketChamadoC C ON C.Codigo = D.CodTicketChamadoC AND C.CodEmp = D.CodEmp
                        WHERE D.NovaAgenda='S' AND D.CodEmp=@CodEmp
                          AND D.DataHoraAgenda > DATEADD(MINUTE,-30,@DataHoraAgenda)
                          AND D.DataHoraAgenda < DATEADD(MINUTE,30,@DataHoraAgenda)
                          AND ISNULL(D.AgendaResolvida,'N')<>'S'
                          AND UPPER(ISNULL(C.Usuario,''))=UPPER(@Usuario)
                        ORDER BY ABS(DATEDIFF(MINUTE,D.DataHoraAgenda,@DataHoraAgenda)) ASC", conn, tx);

                    AddCodEmp(cmdConflito);
                    cmdConflito.Parameters.AddWithValue("@Usuario", usuarioDestino);
                    AddCodEmp(cmdConflito);
                    cmdConflito.Parameters.AddWithValue("@DataHoraAgenda", dataHoraAgenda.Value);

                    using var rdConflito = await cmdConflito.ExecuteReaderAsync();
                    if (await rdConflito.ReadAsync())
                    {
                        var horario = rdConflito.GetDateTime(0);
                        var codTkt = rdConflito.GetInt32(1);
                        throw new Exception(
                            $"Já existe agenda para {usuarioDestino} às {horario:dd/MM/yyyy HH:mm} no ticket #{codTkt}. Mínimo 30 minutos de diferença.");
                    }
                }

                var ehChamadoParaCliente = codTipo == 4 && codUsuarioCliente.HasValue && !string.IsNullOrWhiteSpace(usuarioCliente);
                var usuarioAberturaBanco = ehChamadoParaCliente
    ? usuarioCliente
    : (codTipo == 5 && !string.IsNullOrWhiteSpace(nomeWhatsApp)
        ? nomeWhatsApp.Trim()
        : usuarioAbriuSistema);
                var novoFlag = ehChamadoParaCliente || envioMassa == "S" ? "S" :
                    !string.Equals(usuarioDestino, usuarioAbriuSistema, StringComparison.OrdinalIgnoreCase) ? "S" : "N";

                int ticketId;
                using (var cmd = new SqlCommand(@"
    DECLARE @NovoTicket TABLE (Codigo INT);

    INSERT INTO TicketChamadoC
    (
        CodEmp,
        Status,
        CodSetor,
        CodCategoria,
        DataAbertura,
        DataHoraAbertura,
        Usuario,
        CodUsuario,
        UsuarioUltimaGravacao,
        DataHoraUltimaGravacao,
        CodCliente,
        Assunto,
        CodSituacao,
        Novo,
        CodTipo,
        Prioridade,
        UsuarioAbertura,
        EnvioMassa,
        TelefoneWhatsApp
    )
    OUTPUT INSERTED.Codigo INTO @NovoTicket (Codigo)
    VALUES
    (
        @CodEmp,
        1,
        @Setor,
        NULL,
        CAST(GETDATE() AS DATE),
        GETDATE(),
        @UsuarioDestino,
        @CodUsuario,
        @UsuarioAbertura,
        GETDATE(),
        @Cliente,
        @Assunto,
        @Situacao,
        @Novo,
        @CodTipo,
        @Prioridade,
        @UsuarioAbertura,
        @EnvioMassa,
        @TelefoneWhatsApp
    );

    SELECT Codigo FROM @NovoTicket;
", conn, tx))
                {
                    AddCodEmp(cmd); // Somente uma vez

                    cmd.Parameters.AddWithValue("@Setor", codSetor);
                    cmd.Parameters.AddWithValue("@UsuarioDestino", usuarioDestino);
                    cmd.Parameters.AddWithValue(
                        "@CodUsuario",
                        (object?)codUsuarioCliente ?? DBNull.Value);

                    // Sem cliente (ticket rápido por número ainda não vinculado): grava NULL, igual o webhook
                    cmd.Parameters.Add("@Cliente", SqlDbType.Int).Value =
                        codCliente > 0 ? codCliente : (object)DBNull.Value;
                    cmd.Parameters.AddWithValue("@Assunto", assunto);
                    cmd.Parameters.AddWithValue("@Situacao", codSituacao);
                    cmd.Parameters.AddWithValue("@CodTipo", codTipo);
                    cmd.Parameters.AddWithValue(
                        "@Prioridade",
                        prioridade <= 0 ? 2 : prioridade);

                    cmd.Parameters.AddWithValue("@UsuarioAbertura", usuarioAberturaBanco);
                    cmd.Parameters.AddWithValue("@Novo", novoFlag);
                    cmd.Parameters.AddWithValue("@EnvioMassa", envioMassa);

                    cmd.Parameters.AddWithValue(
                        "@TelefoneWhatsApp",
                        string.IsNullOrWhiteSpace(telefoneWhatsApp)
                            ? DBNull.Value
                            : NormalizarTelefone(telefoneWhatsApp));

                    ticketId = Convert.ToInt32(await cmd.ExecuteScalarAsync());
                }


                using (var cmd = new SqlCommand(@"
                    INSERT INTO TicketChamadoD
                    (CodEmp, CodTicketChamadoC,Anotacao,DataHora,Usuario,Imagem,NomeImagem,
                     LidoSuporte,EnvioCliente,LidoCliente,NovaAgenda,DataHoraAgenda,
                     AgendaResolvida,UltimaNotificacaoAgenda,NotificarAgenda)
                    VALUES
                    (@CodEmp,@Cod,@Desc,GETDATE(),@Usuario,@Imagem,@Nome,
                     'S',@EnvioCliente,@LidoCliente,@NovaAgenda,@DataHoraAgenda,
                     'N',NULL,@NotificarAgenda)", conn, tx))
                {
                    AddCodEmp(cmd);
                    cmd.Parameters.AddWithValue("@Cod", ticketId);
                    AddCodEmp(cmd);
                    cmd.Parameters.AddWithValue("@Desc", descricao);
                    AddCodEmp(cmd);
                    cmd.Parameters.AddWithValue("@Usuario", usuarioAbertura.Trim().ToUpper());
                    AddCodEmp(cmd);
                    cmd.Parameters.AddWithValue("@EnvioCliente", ehChamadoParaCliente ? "S" : "N");
                    AddCodEmp(cmd);
                    cmd.Parameters.Add("@LidoCliente", SqlDbType.VarChar, 1).Value = ehChamadoParaCliente ? "N" : DBNull.Value;
                    AddCodEmp(cmd);
                    cmd.Parameters.AddWithValue("@NovaAgenda", criarAgenda ? "S" : "N");
                    AddCodEmp(cmd);
                    cmd.Parameters.AddWithValue("@NotificarAgenda", criarAgenda && notificarAgenda ? "S" : "N");
                    AddCodEmp(cmd);
                    cmd.Parameters.Add("@DataHoraAgenda", SqlDbType.DateTime).Value =
                        criarAgenda && dataHoraAgenda.HasValue ? dataHoraAgenda.Value : DBNull.Value;
                    AddCodEmp(cmd);
                    cmd.Parameters.Add("@Imagem", SqlDbType.VarBinary, -1).Value = (object?)arquivoBytes ?? DBNull.Value;
                    AddCodEmp(cmd);
                    cmd.Parameters.Add("@Nome", SqlDbType.NVarChar, 255).Value = (object?)nomeArquivo ?? DBNull.Value;
                    await cmd.ExecuteNonQueryAsync();
                }

                tx.Commit();
                return ticketId;
            }
            catch { tx.Rollback(); throw; }
        }

        public async Task<List<string>> ListarUsuariosAsync()
        {
            var lista = new List<string>();
            using var con = new SqlConnection(_conn);
            await con.OpenAsync();
            using var cmd = new SqlCommand(
                "SELECT Usuario FROM Usuario WHERE CodEmp=@CodEmp AND ISNULL(Inativo,'N')='N' AND ISNULL(Help,'N')='S' ORDER BY Usuario", con);
            AddCodEmp(cmd);
            using var rd = await cmd.ExecuteReaderAsync();
            while (await rd.ReadAsync())
                lista.Add(rd.GetString(0));
            return lista;
        }

        public async Task<TicketsPendentesDto> ObterPendentesParaUsuarioAsync(string usuario)
        {
            usuario = usuario.Trim().ToUpper();
            var tickets = await ListarChamadosAsync();

            var ticketsNovos = tickets
                .Where(t => t.CodSituacao == 1 && t.Novo == "S"
                    && !string.IsNullOrWhiteSpace(t.Usuario)
                    && t.Usuario.Trim().ToUpper() == usuario)
                .OrderByDescending(t => t.Codigo).ToList();

            var ticketsAtualizar = tickets
                .Where(t => t.CodSituacao == 4
                    && !string.IsNullOrWhiteSpace(t.Usuario)
                    && t.Usuario.Trim().ToUpper() == usuario)
                .OrderByDescending(t => t.Codigo).ToList();

            return new TicketsPendentesDto
            {
                Novos = ticketsNovos.Count,
                Atualizar = ticketsAtualizar.Count,
                UltimoTicketId = ticketsNovos.FirstOrDefault()?.Codigo ?? 0,
                UltimoTicketAtualizarId = ticketsAtualizar.FirstOrDefault()?.Codigo ?? 0,
                TicketsNovos = ticketsNovos.Select(t => t.Codigo).ToList(),
                TicketsAtualizar = ticketsAtualizar.Select(t => t.Codigo).ToList()
            };
        }

        public async Task<int> GetQuantidadeTicketsNovosAsync(string usuario)
        {
            if (string.IsNullOrWhiteSpace(usuario)) return 0;

            const string sql = @"
                SELECT COUNT(1) FROM TicketChamadoC
                WHERE CodEmp = @CodEmp
                  AND ISNULL(Novo,'N')='S'
                  AND ISNULL(CodSituacao,1)<>3
                  AND ISNULL(ChatInterno,'N')<>'S'
                  AND (
                        UPPER(LTRIM(RTRIM(ISNULL(Usuario,''))))=UPPER(LTRIM(RTRIM(@Usuario)))
                        OR UPPER(LTRIM(RTRIM(ISNULL(Usuario,''))))
                           IN ('','WHATSAPP','NOVO','CLIENTE')
                        -- ticket de outro atendente nunca conta para mim (mesmo que ele esteja offline)
                      )";

            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();
            using var cmd = new SqlCommand(sql, conn);
            AddCodEmp(cmd);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@Usuario", usuario.Trim());
            var result = await cmd.ExecuteScalarAsync();
            return result == null || result == DBNull.Value ? 0 : Convert.ToInt32(result);
        }

        public async Task MarcarComoAbertoAsync(int ticketId)
        {
            using var con = new SqlConnection(_conn);
            await con.OpenAsync();
            // Só marca como lido se já houver responsável humano definido
            using var cmd = new SqlCommand(@"
        UPDATE TicketChamadoC SET Novo='N'
        WHERE Codigo = @Id AND CodEmp = @CodEmp
          AND UPPER(LTRIM(RTRIM(ISNULL(Usuario,'')))) NOT IN ('','NOVO','WHATSAPP','CLIENTE','BOT','SISTEMA')", con);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@Id", ticketId);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task<(bool Sucesso, string Mensagem)> EnviarMensagemNoChatAsync(
            int codTicket, string texto, string usuario)
        {
            try
            {
                using var con = new SqlConnection(_conn);
                await con.OpenAsync();

                var usuarioAtual = (usuario ?? "").Trim().ToUpper();
                string responsavelTicket = "";

                using (var cmdR = new SqlCommand(
                    "SELECT Usuario FROM TicketChamadoC WHERE Codigo=@CodTicket AND CodEmp=@CodEmp", con))
                {
                    AddCodEmp(cmdR);
                    cmdR.Parameters.AddWithValue("@CodTicket", codTicket);
                    responsavelTicket = (await cmdR.ExecuteScalarAsync())?.ToString()?.Trim().ToUpper() ?? "";
                }

                var envioCliente = usuarioAtual == responsavelTicket ? "N" : "S";

                using (var cmd = new SqlCommand(@"
                    INSERT INTO TicketChamadoD
                    (CodEmp, CodTicketChamadoC,Anotacao,DataHora,Usuario,EnvioCliente)
                    VALUES(@CodEmp,@CodTicket,@Anotacao,GETDATE(),@Usuario,@EnvioCliente)", con))
                {
                    AddCodEmp(cmd);
                    cmd.Parameters.AddWithValue("@CodTicket", codTicket);
                    AddCodEmp(cmd);
                    cmd.Parameters.AddWithValue("@Anotacao", texto);
                    AddCodEmp(cmd);
                    cmd.Parameters.AddWithValue("@Usuario", usuarioAtual);
                    AddCodEmp(cmd);
                    cmd.Parameters.AddWithValue("@EnvioCliente", envioCliente);
                    await cmd.ExecuteNonQueryAsync();
                }

                using (var cmdU = new SqlCommand(@"
                    UPDATE TicketChamadoC
                    SET Novo=CASE WHEN @EnvioCliente='S' THEN 'S' ELSE 'N' END,
                        CodSituacao=CASE WHEN @EnvioCliente='S' THEN 4 ELSE CodSituacao END,
                        Usuario=@Responsavel, DataHoraUltimaGravacao=GETDATE()
                    WHERE Codigo=@Cod AND CodEmp=@CodEmp", con))
                {
                    AddCodEmp(cmdU);
                    cmdU.Parameters.AddWithValue("@Cod", codTicket);
                    AddCodEmp(cmdU);
                    cmdU.Parameters.AddWithValue("@Responsavel", responsavelTicket);
                    AddCodEmp(cmdU);
                    cmdU.Parameters.AddWithValue("@EnvioCliente", envioCliente);
                    await cmdU.ExecuteNonQueryAsync();
                }

                return (true, "OK");
            }
            catch (Exception ex) { return (false, ex.Message); }
        }

        public async Task<List<UsuarioClienteDto>> ObterUsuariosClienteAsync(int codCliente)
        {
            var lista = new List<UsuarioClienteDto>();
            using var conn = new SqlConnection(_conn);
            using var cmd = new SqlCommand(@"
                SELECT Codigo, CodCliente, Usuario
                FROM UsuarioClienteEvolutTech
                WHERE CodEmp = @CodEmp
                  AND CodCliente=@CodCliente ORDER BY Usuario", conn);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@CodCliente", codCliente);
            await conn.OpenAsync();
            using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                lista.Add(new UsuarioClienteDto
                {
                    Codigo = Convert.ToInt32(reader["Codigo"]),
                    CodCliente = Convert.ToInt32(reader["CodCliente"]),
                    Usuario = reader["Usuario"]?.ToString() ?? ""
                });
            return lista;
        }

        public async Task<(bool Sucesso, string Mensagem, int TotalCriados)>
            CriarChamadosEmMassaMensalistasAsync(
                string assunto, string descricao, int codSetor, int codSituacao,
                int codTipo, int prioridade, string usuarioResponsavel,
                IBrowserFile? arquivo, string usuarioAbertura)
        {
            try
            {
                var destinos = new List<(int CodCliente, int CodUsuarioCliente, string UsuarioCliente)>();

                using (var conn = new SqlConnection(_conn))
                {
                    await conn.OpenAsync();
                    using var cmd = new SqlCommand(@"
                        SELECT C.Codigo, U.Codigo, U.Usuario
                        FROM Cliente C
                        INNER JOIN UsuarioClienteEvolutTech U ON U.CodCliente=C.Codigo AND U.CodEmp=C.CodEmp
                        WHERE C.CodEmp = @CodEmp
                          AND ISNULL(C.ClienteMensalista,'N')='S'
                          AND ISNULL(U.Usuario,'')<>''
                        ORDER BY C.Codigo, U.Usuario", conn);
                    AddCodEmp(cmd);
                    using var rd = await cmd.ExecuteReaderAsync();
                    while (await rd.ReadAsync())
                        destinos.Add((
                            Convert.ToInt32(rd[0]),
                            Convert.ToInt32(rd[1]),
                            rd[2]?.ToString()?.Trim().ToUpper() ?? ""
                        ));
                }

                if (destinos.Count == 0)
                    return (false, "Nenhum usuário de cliente mensalista encontrado.", 0);

                int totalCriados = 0;
                var erros = new List<string>();

                foreach (var d in destinos)
                {
                    try
                    {
                        await CriarChamadoComAnexoAsync(
                            assunto, descricao, d.CodCliente, codSetor, codSituacao,
                            4, prioridade, usuarioResponsavel, arquivo, usuarioAbertura,
                            d.CodUsuarioCliente, d.UsuarioCliente, "S");
                        totalCriados++;
                    }
                    catch (Exception ex)
                    {
                        erros.Add($"Cliente {d.CodCliente} / {d.UsuarioCliente}: {ex.Message}");
                    }
                }

                if (totalCriados == 0)
                    return (false, "Nenhum ticket criado. " + string.Join(" | ", erros.Take(5)), 0);

                return erros.Count > 0
                    ? (true, $"Parcial: {totalCriados} criados, {erros.Count} erros.", totalCriados)
                    : (true, $"Concluído: {totalCriados} tickets.", totalCriados);
            }
            catch (Exception ex) { return (false, "Erro: " + ex.Message, 0); }
        }

        public async Task<List<TicketChamadoDModel>> BuscarAgendasVencidasAsync(string usuario)
        {
            var lista = new List<TicketChamadoDModel>();
            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();

            using var cmd = new SqlCommand(@"
                SELECT D.Codigo, D.CodTicketChamadoC, D.Anotacao, D.DataHora,
                       C.Usuario, D.DataHoraAgenda, D.UltimaNotificacaoAgenda
                FROM TicketChamadoD D
                INNER JOIN TicketChamadoC C ON C.Codigo=D.CodTicketChamadoC AND C.CodEmp=D.CodEmp
                WHERE D.NovaAgenda='S'
                  AND D.CodEmp=@CodEmp
                  AND ISNULL(D.AgendaResolvida,'N')='N'
                  AND ISNULL(D.NotificarAgenda,'S')='S'
                  AND D.DataHoraAgenda<=GETDATE()
                  AND ISNULL(C.ChatInterno,'N')<>'S'
                  AND UPPER(ISNULL(C.Usuario,''))=UPPER(@Usuario)
                  AND (D.UltimaNotificacaoAgenda IS NULL
                       OR DATEDIFF(MINUTE,D.UltimaNotificacaoAgenda,GETDATE())>=5)
                ORDER BY D.DataHoraAgenda ASC", conn);

            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@Usuario", usuario.Trim().ToUpper());
            using var rd = await cmd.ExecuteReaderAsync();
            while (await rd.ReadAsync())
                lista.Add(new TicketChamadoDModel
                {
                    Codigo = Convert.ToInt32(rd["Codigo"]),
                    CodTicketChamadoC = Convert.ToInt32(rd["CodTicketChamadoC"]),
                    Anotacao = rd["Anotacao"]?.ToString() ?? "",
                    DataHora = Convert.ToDateTime(rd["DataHora"]),
                    Usuario = rd["Usuario"]?.ToString() ?? "",
                    NovaAgenda = "S",
                    AgendaResolvida = "N",
                    DataHoraAgenda = rd["DataHoraAgenda"] == DBNull.Value ? null : Convert.ToDateTime(rd["DataHoraAgenda"]),
                    UltimaNotificacaoAgenda = rd["UltimaNotificacaoAgenda"] == DBNull.Value ? null : Convert.ToDateTime(rd["UltimaNotificacaoAgenda"])
                });
            return lista;
        }

        public async Task AtualizarUltimaNotificacaoAgendaAsync(int codigoDetalhe)
        {
            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();
            using var cmd = new SqlCommand(
                "UPDATE TicketChamadoD SET UltimaNotificacaoAgenda=GETDATE() WHERE Codigo=@Codigo AND CodEmp=@CodEmp", conn);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@Codigo", codigoDetalhe);
            await cmd.ExecuteNonQueryAsync();
        }

        // Colunas de "quem finalizou a agenda" (criadas na primeira vez; ADD de coluna NULL não reescreve a tabela)
        private static volatile bool _colunasAgendaOk;

        private static async Task GarantirColunasAgendaAsync(SqlConnection conn)
        {
            if (_colunasAgendaOk) return;
            using var cmd = new SqlCommand(@"
IF COL_LENGTH('dbo.TicketChamadoD', 'AgendaResolvidaPor') IS NULL
    ALTER TABLE dbo.TicketChamadoD ADD AgendaResolvidaPor NVARCHAR(100) NULL;
IF COL_LENGTH('dbo.TicketChamadoD', 'AgendaResolvidaEm') IS NULL
    ALTER TABLE dbo.TicketChamadoD ADD AgendaResolvidaEm DATETIME NULL;", conn);
            await cmd.ExecuteNonQueryAsync();
            _colunasAgendaOk = true;
        }

        public async Task ResolverAgendaAsync(int codigoDetalhe)
        {
            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();
            await GarantirColunasAgendaAsync(conn);
            using var cmd = new SqlCommand(@"
UPDATE TicketChamadoD
SET AgendaResolvida='S', NotificarAgenda='N', AgendaResolvidaPor=@Por, AgendaResolvidaEm=GETDATE()
WHERE Codigo=@Codigo AND CodEmp=@CodEmp", conn);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@Codigo", codigoDetalhe);
            cmd.Parameters.AddWithValue("@Por", (_state.CurrentUser ?? "").Trim().ToUpperInvariant());
            await cmd.ExecuteNonQueryAsync();
        }

        /// <summary>Volta a agenda do ticket para pendente (desfazer o finalizar).</summary>
        public async Task ReabrirAgendaTicketAsync(int codigoDetalhe)
        {
            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();
            await GarantirColunasAgendaAsync(conn);
            using var cmd = new SqlCommand(@"
UPDATE TicketChamadoD
SET AgendaResolvida='N', NotificarAgenda='S', AgendaResolvidaPor=NULL, AgendaResolvidaEm=NULL
WHERE Codigo=@Codigo AND CodEmp=@CodEmp", conn);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@Codigo", codigoDetalhe);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task ResolverAgendasDoTicketAsync(int codTicket)
        {
            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();
            using var cmd = new SqlCommand(@"
                UPDATE TicketChamadoD SET AgendaResolvida='S',NotificarAgenda='N'
                WHERE CodTicketChamadoC=@CodTicket AND CodEmp=@CodEmp
                  AND NovaAgenda='S'
                  AND ISNULL(AgendaResolvida,'N')='N'", conn);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@CodTicket", codTicket);
            await cmd.ExecuteNonQueryAsync();
        }

        /// <summary>
        /// Agendas de ticket da tela de Agendas: as pendentes sempre (inclusive atrasadas) e as resolvidas
        /// só do período <paramref name="de"/>–<paramref name="ate"/> (sem período: todas).
        /// </summary>
        public async Task<List<TicketChamadoDModel>> BuscarAgendasTicketsAsync(string? usuario = null,
            DateTime? de = null, DateTime? ate = null)
        {
            var lista = new List<TicketChamadoDModel>();
            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();

            var filtrar = !string.IsNullOrWhiteSpace(usuario) && usuario != "TODOS";
            await GarantirColunasAgendaAsync(conn);

            using var cmd = new SqlCommand(@"
                SELECT D.Codigo, D.CodTicketChamadoC, D.Anotacao, D.DataHora,
                       C.Usuario, ISNULL(D.NovaAgenda,'N'), D.DataHoraAgenda,
                       ISNULL(D.AgendaResolvida,'N'), D.UltimaNotificacaoAgenda,
                       ISNULL(D.NotificarAgenda,'S'), D.AgendaResolvidaPor, D.AgendaResolvidaEm
                FROM TicketChamadoD D
                INNER JOIN TicketChamadoC C ON C.Codigo=D.CodTicketChamadoC AND C.CodEmp=D.CodEmp
                WHERE D.NovaAgenda='S' AND D.CodEmp=@CodEmp AND D.DataHoraAgenda IS NOT NULL
                  AND (@De IS NULL OR ISNULL(D.AgendaResolvida,'N')='N'
                       OR (D.DataHoraAgenda >= @De AND D.DataHoraAgenda < @AteMais1))
                  -- ticket finalizado: a agenda continua até ser resolvida na tela de Agendas
                  AND (ISNULL(C.CodSituacao,1)<>3 OR ISNULL(D.AgendaResolvida,'N')='N')
                  AND ISNULL(C.ChatInterno,'N')<>'S'
                  AND (@FiltrarUsuario=0 OR UPPER(ISNULL(C.Usuario,''))=UPPER(@Usuario))
                ORDER BY D.DataHoraAgenda ASC", conn);

            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@FiltrarUsuario", filtrar ? 1 : 0);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@Usuario", usuario?.Trim().ToUpper() ?? "");
            cmd.Parameters.Add("@De", SqlDbType.DateTime).Value = de.HasValue ? de.Value.Date : (object)DBNull.Value;
            cmd.Parameters.Add("@AteMais1", SqlDbType.DateTime).Value =
                de.HasValue ? (ate ?? de.Value).Date.AddDays(1) : (object)DBNull.Value;

            using var rd = await cmd.ExecuteReaderAsync();
            while (await rd.ReadAsync())
                lista.Add(new TicketChamadoDModel
                {
                    Codigo = Convert.ToInt32(rd[0]),
                    CodTicketChamadoC = Convert.ToInt32(rd[1]),
                    Anotacao = rd[2]?.ToString() ?? "",
                    DataHora = Convert.ToDateTime(rd[3]),
                    Usuario = rd[4]?.ToString() ?? "",
                    NovaAgenda = rd[5]?.ToString() ?? "S",
                    AgendaResolvida = rd[7]?.ToString() ?? "N",
                    DataHoraAgenda = rd[6] == DBNull.Value ? null : Convert.ToDateTime(rd[6]),
                    UltimaNotificacaoAgenda = rd[8] == DBNull.Value ? null : Convert.ToDateTime(rd[8]),
                    NotificarAgenda = rd[9]?.ToString() ?? "S",
                    AgendaResolvidaPor = rd[10] == DBNull.Value ? null : rd[10].ToString(),
                    AgendaResolvidaEm = rd[11] == DBNull.Value ? null : Convert.ToDateTime(rd[11])
                });
            return lista;
        }

        public Task FinalizarAgendaTicketAsync(int codigoDetalhe) => ResolverAgendaAsync(codigoDetalhe);

        public async Task AlterarSetorAsync(int ticketId, int novoSetor, string usuarioQueAlterou)
        {
            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();
            using var cmd = new SqlCommand(@"
                UPDATE TicketChamadoC
                SET CodSetor=@setor, UsuarioUltimaGravacao=@usuario, DataHoraUltimaGravacao=GETDATE()
                WHERE Codigo=@id AND CodEmp=@CodEmp", conn);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@setor", novoSetor);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@usuario", usuarioQueAlterou.Trim().ToUpper());
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@id", ticketId);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task MarcarComoLidoSuporteAsync(int ticketId, string usuario)
        {
            using var con = new SqlConnection(_conn);
            await con.OpenAsync();
            var usuarioAtual = (usuario ?? "").Trim().ToUpper();
            using var cmd = new SqlCommand(@"
                UPDATE TicketChamadoD SET LidoSuporte='S'
                WHERE CodTicketChamadoC=@TicketId AND CodEmp=@CodEmp
                  AND ISNULL(EnvioCliente,'N')='S'
                  AND ISNULL(LidoSuporte,'N')<>'S';
                UPDATE TicketChamadoC SET Novo='N'
                WHERE Codigo=@TicketId
                  AND UPPER(ISNULL(Usuario,''))=UPPER(@Usuario);", con);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@TicketId", ticketId);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@Usuario", usuarioAtual);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task<string> BuscarUltimaAnotacaoClienteAsync(int codTicket)
        {
            using var con = new SqlConnection(_conn);
            await con.OpenAsync();
            using var cmd = new SqlCommand(@"
                SELECT TOP 1 Anotacao FROM TicketChamadoD
                WHERE CodTicketChamadoC=@CodTicket AND CodEmp=@CodEmp AND ISNULL(EnvioCliente,'N')='S'
                ORDER BY DataHora DESC, Codigo DESC", con);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@CodTicket", codTicket);
            return (await cmd.ExecuteScalarAsync())?.ToString() ?? "";
        }

        public async Task ExcluirMensagemClienteAsync(int codigoDetalhe, string usuarioQueExcluiu)
        {
            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();
            using var cmd = new SqlCommand(@"
                UPDATE TicketChamadoD SET MensagemExcluida='S'
                WHERE Codigo=@Codigo AND CodEmp=@CodEmp AND ISNULL(EnvioCliente,'N')<>'S'", conn);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@Codigo", codigoDetalhe);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task EditarMensagemAsync(int codigoDetalhe, string novaMensagem, string usuarioQueEditou)
        {
            if (string.IsNullOrWhiteSpace(novaMensagem))
                throw new Exception("A mensagem não pode ficar vazia.");

            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();
            using var cmd = new SqlCommand(@"
                UPDATE TicketChamadoD SET Anotacao=@NovaMensagem, Alterado='S'
                WHERE Codigo=@Codigo AND CodEmp=@CodEmp
                  AND UPPER(ISNULL(Usuario,''))=UPPER(@Usuario)
                  AND ISNULL(EnvioCliente,'N')<>'S'
                  AND ISNULL(MensagemExcluida,'N')<>'S'
                  AND ISNULL(Anotacao,'')<>''
                  AND Audio IS NULL", conn);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@Codigo", codigoDetalhe);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@NovaMensagem", novaMensagem.Trim());
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@Usuario", usuarioQueEditou.Trim().ToUpper());
            if (await cmd.ExecuteNonQueryAsync() == 0)
                throw new Exception("Essa mensagem não pode ser editada.");
        }

        public async Task RegistrarVisualizacaoTicketAsync(int codTicket, string usuario)
        {
            if (codTicket <= 0 || string.IsNullOrWhiteSpace(usuario)) return;
            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();
            using var cmd = new SqlCommand(@"
                UPDATE Usuario
                SET TicketVisualizando=@CodTicket, DataHoraVisualizando=GETDATE()
                WHERE UPPER(LTRIM(RTRIM(Usuario)))=UPPER(LTRIM(RTRIM(@Usuario)))
                  AND CodEmp = @CodEmp
                  AND ISNULL(Inativo,'N')='N'", conn);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@CodTicket", codTicket);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@Usuario", usuario.Trim());
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task RemoverVisualizacaoTicketAsync(int codTicket, string usuario)
        {
            if (codTicket <= 0 || string.IsNullOrWhiteSpace(usuario)) return;
            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();
            using var cmd = new SqlCommand(@"
                UPDATE Usuario
                SET TicketVisualizando=NULL, DataHoraVisualizando=NULL
                WHERE UPPER(LTRIM(RTRIM(Usuario)))=UPPER(LTRIM(RTRIM(@Usuario)))
                  AND CodEmp = @CodEmp
                  AND TicketVisualizando=@CodTicket", conn);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@CodTicket", codTicket);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@Usuario", usuario.Trim());
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task<List<TicketVisualizacaoUsuarioModel>> ObterVisualizadoresTicketAsync(int codTicket)
        {
            var lista = new List<TicketVisualizacaoUsuarioModel>();
            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();

            using (var cmdLimpar = new SqlCommand(@"
                UPDATE Usuario SET TicketVisualizando=NULL, DataHoraVisualizando=NULL
                WHERE CodEmp = @CodEmp
                  AND DataHoraVisualizando < DATEADD(SECOND,-45,GETDATE())", conn))
            {
                AddCodEmp(cmdLimpar);
                await cmdLimpar.ExecuteNonQueryAsync();
            }

            using var cmdSelect = new SqlCommand(@"
    SELECT LTRIM(RTRIM(Usuario)), DataHoraVisualizando
    FROM Usuario
    WHERE CodEmp = @CodEmp
      AND TicketVisualizando=@CodTicket
      AND ISNULL(Inativo,'N')='N'
    ORDER BY Usuario", conn);
            AddCodEmp(cmdSelect);
            cmdSelect.Parameters.AddWithValue("@CodTicket", codTicket);

            using var reader = await cmdSelect.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                lista.Add(new TicketVisualizacaoUsuarioModel
                {
                    Usuario = reader.IsDBNull(0) ? "" : reader.GetString(0),
                    DataHoraUltimaAtualizacao = reader.GetDateTime(1)
                });
            return lista;
        }

        public async Task<(bool TemConflito, string Mensagem)> VerificarConflitoAgendaTicketAsync(
            string usuarioResponsavel, DateTime dataHoraAgenda, int? ignorarCodigoDetalhe = null)
        {
            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();

            using var cmd = new SqlCommand(@"
                SELECT TOP 1 D.DataHoraAgenda, D.CodTicketChamadoC
                FROM TicketChamadoD D
                INNER JOIN TicketChamadoC C ON C.Codigo=D.CodTicketChamadoC AND C.CodEmp=D.CodEmp
                WHERE D.NovaAgenda='S' AND D.CodEmp=@CodEmp
                  AND D.DataHoraAgenda > DATEADD(MINUTE,-30,@DataHoraAgenda)
                  AND D.DataHoraAgenda < DATEADD(MINUTE,30,@DataHoraAgenda)
                  AND ISNULL(D.AgendaResolvida,'N')<>'S'
                  AND UPPER(ISNULL(C.Usuario,''))=UPPER(@Usuario)
                  AND (@IgnorarCodigoDetalhe IS NULL OR D.Codigo<>@IgnorarCodigoDetalhe)
                ORDER BY ABS(DATEDIFF(MINUTE,D.DataHoraAgenda,@DataHoraAgenda)) ASC", conn);

            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@Usuario", usuarioResponsavel.Trim().ToUpper());
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@DataHoraAgenda", dataHoraAgenda);
            AddCodEmp(cmd);
            cmd.Parameters.Add("@IgnorarCodigoDetalhe", SqlDbType.Int).Value =
                ignorarCodigoDetalhe.HasValue ? ignorarCodigoDetalhe.Value : DBNull.Value;

            using var rd = await cmd.ExecuteReaderAsync();
            if (await rd.ReadAsync())
            {
                var horario = Convert.ToDateTime(rd["DataHoraAgenda"]);
                var codTkt = Convert.ToInt32(rd["CodTicketChamadoC"]);
                return (true,
                    $"Já existe agenda para {usuarioResponsavel} às {horario:dd/MM/yyyy HH:mm} no ticket #{codTkt}. Mínimo 30 minutos de diferença.");
            }
            return (false, "");
        }

        public async Task<List<WhatsAppContatoDto>> BuscarTelefonesWhatsAppClienteAsync(int codCliente)
        {
            var lista = new List<WhatsAppContatoDto>();
            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();

            using var cmd = new SqlCommand(@"
        SELECT
            ISNULL(
                NULLIF(
                    CASE
                        WHEN LTRIM(RTRIM(ISNULL(UsuarioAbertura,''))) <> ''
                         AND NOT EXISTS (
                            SELECT 1 FROM Usuario U
                            WHERE U.CodEmp = @CodEmp
                              AND UPPER(LTRIM(RTRIM(U.Usuario)))
                                = UPPER(LTRIM(RTRIM(UsuarioAbertura)))
                              AND ISNULL(U.Inativo,'N') = 'N'
                              AND ISNULL(U.Help,'N') = 'S'
                         )
                        THEN LTRIM(RTRIM(UsuarioAbertura))
                        ELSE NULL
                    END
                ,''),
                'Contato'
            ) AS Nome,
            TelefoneWhatsApp,
            MAX(ISNULL(DataHoraUltimaGravacao, DataHoraAbertura)) AS UltimaData
        FROM TicketChamadoC
        WHERE CodEmp = @CodEmp
          AND CodCliente = @CodCliente
          AND ISNULL(TelefoneWhatsApp,'') <> ''
        GROUP BY
            TelefoneWhatsApp,
            UsuarioAbertura
        ORDER BY UltimaData DESC", conn);

            AddCodEmp(cmd);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@CodCliente", codCliente);

            using var rd = await cmd.ExecuteReaderAsync();
            while (await rd.ReadAsync())
                lista.Add(new WhatsAppContatoDto
                {
                    Nome = rd[0]?.ToString() ?? "",
                    Telefone = rd[1]?.ToString() ?? ""
                });

            return lista;
        }

        public async Task<List<TicketChamadoCModel>> ListarTicketsDoClienteAsync(
            int codCliente, int ticketAtualId)
        {
            var lista = new List<TicketChamadoCModel>();
            using var con = new SqlConnection(_conn);
            await con.OpenAsync();

            using var cmd = new SqlCommand(@"
                SELECT TOP 100
                    T.Codigo, T.CodSetor, T.CodCliente,
                    C.Nome, C.Apelido, T.Assunto, T.Usuario, T.UsuarioAbertura,
                    T.CodSituacao, T.DataHoraAbertura, T.DataHoraUltimaGravacao, T.Novo,
                    ISNULL(T.CodTipo,1), ISNULL(T.Prioridade,2),
                    F.FotoUrl AS FotoClienteUrl
                FROM TicketChamadoC T
                LEFT JOIN Cliente C ON C.Codigo=T.CodCliente AND C.CodEmp=T.CodEmp
                LEFT JOIN ClienteWhatsAppFoto F
                       ON F.CodEmp = T.CodEmp
                      AND F.Telefone = REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(ISNULL(T.TelefoneWhatsApp, ''), '+', ''), ' ', ''), '-', ''), '(', ''), ')', ''), '.', '')
                WHERE T.CodEmp = @CodEmp
                  AND T.CodCliente=@CodCliente AND T.Codigo<>@TicketAtualId
                  AND ISNULL(T.ChatInterno,'N')<>'S'
                ORDER BY ISNULL(T.DataHoraUltimaGravacao,T.DataHoraAbertura) DESC, T.Codigo DESC", con);

            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@CodCliente", codCliente);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@TicketAtualId", ticketAtualId);

            using var rd = await cmd.ExecuteReaderAsync();
            while (await rd.ReadAsync())
                lista.Add(new TicketChamadoCModel
                {
                    Codigo = rd.GetInt32(0),
                    CodSetor = rd.GetInt32(1),
                    CodCliente = rd.GetInt32(2),
                    NomeCliente = rd.IsDBNull(3) ? null : rd.GetString(3),
                    ApelidoCliente = rd.IsDBNull(4) ? null : rd.GetString(4),
                    Assunto = rd.IsDBNull(5) ? "" : rd.GetString(5),
                    Usuario = rd.IsDBNull(6) ? null : rd.GetString(6),
                    UsuarioAbertura = rd.IsDBNull(7) ? null : rd.GetString(7),
                    CodSituacao = rd.GetInt32(8),
                    DataHoraAbertura = rd.GetDateTime(9),
                    DataHoraUltimaGravacao = rd.IsDBNull(10) ? rd.GetDateTime(9) : rd.GetDateTime(10),
                    Novo = rd.IsDBNull(11) ? "N" : rd.GetString(11),
                    CodTipo = rd.GetInt32(12),
                    Prioridade = rd.GetInt32(13),
                    FotoClienteUrl = rd.IsDBNull(14) ? null : rd.GetString(14)
                });
            return lista;
        }

        // Mantido para compatibilidade com outros pontos que ainda chamem este método
        private async Task<string> MontarHistoricoTicketAsync(SqlConnection con, int codTicket)
        {
            using var cmd = new SqlCommand(@"
                SELECT TOP 10 Usuario, Anotacao, DataHora, EnvioCliente, StatusWhatsApp
                FROM TicketChamadoD
                WHERE CodTicketChamadoC=@CodTicket AND CodEmp=@CodEmp
                ORDER BY DataHora DESC, Codigo DESC", con);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@CodTicket", codTicket);

            var linhas = new List<string>();
            using var rd = await cmd.ExecuteReaderAsync();
            while (await rd.ReadAsync())
                linhas.Add(
                    $"{rd["Usuario"]} | EnvioCliente={rd["EnvioCliente"]} | Status={rd["StatusWhatsApp"]}: {rd["Anotacao"]}");

            linhas.Reverse();
            return string.Join(Environment.NewLine, linhas);
        }

        /// <summary>
        /// Mantido para compatibilidade com chamadas externas que usem o nome antigo.
        /// Internamente delega para SalvarMensagemAutomaticaAsync com status 'pending'.
        /// 
        /// ATENÇÃO: prefira chamar SalvarMensagemAutomaticaAsync diretamente com
        /// 'saudacao_auto' ou 'aguarde_auto' para evitar que apareça como mensagem
        /// pendente de envio no histórico.
        /// </summary>
        private async Task InserirRespostaIaAsync(SqlConnection con, int codTicket, string resposta)
        {
            // Tenta atualizar a trava ia_processing existente
            using (var cmdUpd = new SqlCommand(@"
                UPDATE TicketChamadoD
                SET Anotacao       = @Resposta,
                    DataHora       = GETDATE(),
                    Usuario        = 'EvolutTech',
                    EnvioCliente   = 'N',
                    LidoCliente    = 'N',
                    LidoSuporte    = 'S',
                    StatusWhatsApp = 'pending'
                WHERE Codigo = (
                    SELECT TOP 1 Codigo FROM TicketChamadoD
                    WHERE CodTicketChamadoC = @CodTicket AND CodEmp = @CodEmp
                      AND ISNULL(StatusWhatsApp,'') = 'ia_processing'
                    ORDER BY DataHora DESC, Codigo DESC
                )
                  AND CodEmp = @CodEmp", con))
            {
                AddCodEmp(cmdUpd);
                cmdUpd.Parameters.AddWithValue("@CodTicket", codTicket);
                AddCodEmp(cmdUpd);
                cmdUpd.Parameters.AddWithValue("@Resposta", resposta);
                if (await cmdUpd.ExecuteNonQueryAsync() > 0) return;
            }

            // Se não havia trava, insere diretamente
            using var cmdIns = new SqlCommand(@"
                INSERT INTO TicketChamadoD
                (CodEmp, CodTicketChamadoC, Anotacao, DataHora, Usuario,
                 EnvioCliente, LidoCliente, LidoSuporte, StatusWhatsApp, MensagemExcluida)
                VALUES
                (@CodEmp, @CodTicket, @Resposta, GETDATE(), 'EvolutTech',
                 'N', 'N', 'S', 'pending', 'N')", con);

            AddCodEmp(cmdIns);
            cmdIns.Parameters.AddWithValue("@CodTicket", codTicket);
            AddCodEmp(cmdIns);
            cmdIns.Parameters.AddWithValue("@Resposta", resposta);
            await cmdIns.ExecuteNonQueryAsync();
        }
        // ── Log interno no banco ────────────────────────────────────────────
        // Tabela criada via script SQL (ver abaixo).
        // Para consultar: SELECT * FROM WhatsAppSaudacaoLog ORDER BY DataHora DESC
        private void Log(string mensagem)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await using var con = new SqlConnection(_conn);
                    await con.OpenAsync();
                    await using var cmd = new SqlCommand(@"
                INSERT INTO WhatsAppSaudacaoLog (CodEmp, DataHora, Mensagem)
                VALUES (@CodEmp, GETDATE(), @Msg)", con);
                    AddCodEmp(cmd);
                    cmd.Parameters.AddWithValue("@Msg",
                        mensagem?.Length > 4000 ? mensagem.Substring(0, 4000) : (mensagem ?? ""));
                    await cmd.ExecuteNonQueryAsync();
                }
                catch { }
            });
        }

        private async Task AnalisarContextoClienteAsync(int codTicket, int codEmp)
        {
            try
            {
                using var con = new SqlConnection(_conn);
                await con.OpenAsync();

                // Busca todas as mensagens do cliente neste ticket
                var mensagens = new List<string>();
                using (var cmd = new SqlCommand(@"
    SELECT TOP 20 Anotacao
    FROM TicketChamadoD
    WHERE CodTicketChamadoC = @CodTicket AND CodEmp = @CodEmp
      AND ISNULL(EnvioCliente,'N') = 'S'
      AND ISNULL(MensagemExcluida,'N') = 'N'
      AND ISNULL(Anotacao,'') <> ''
    ORDER BY DataHora ASC", con))
                {
                    AddCodEmp(cmd, codEmp);
                    cmd.Parameters.AddWithValue("@CodTicket", codTicket);
                    using var rd = await cmd.ExecuteReaderAsync();
                    while (await rd.ReadAsync())
                        mensagens.Add(rd.GetString(0));
                }

                if (!mensagens.Any()) return;

                var contexto = string.Join("\n", mensagens);
                var (assunto, sentimento, emoji) = await _openAi.AnalisarContextoClienteAsync(contexto);

                // Salva no ticket
                using var cmdUpd = new SqlCommand(@"
            UPDATE TicketChamadoC
            SET AssuntoSugerido = @Assunto,
                SentimentoCliente = @Sentimento,
                SentimentoEmoji = @Emoji,
                AssuntoSugeridoStatus = 'pendente'
            WHERE Codigo = @CodTicket AND CodEmp = @CodEmp
              AND ISNULL(AssuntoSugeridoStatus,'') <> 'aplicado'", con);

                AddCodEmp(cmdUpd, codEmp);
                cmdUpd.Parameters.AddWithValue("@CodTicket", codTicket);
                cmdUpd.Parameters.AddWithValue("@Assunto", assunto);
                cmdUpd.Parameters.AddWithValue("@Sentimento", sentimento);
                cmdUpd.Parameters.AddWithValue("@Emoji", emoji);
                await cmdUpd.ExecuteNonQueryAsync();

                Log($"[ANALISE] Ticket #{codTicket} | Assunto: {assunto} | Sentimento: {sentimento} {emoji}");
                _monitor.Log(LogCategory.Tickets, LogSeverity.Info,    // ← ADD
                    $"Contexto analisado ticket #{codTicket}",
                    $"assunto={assunto} sentimento={sentimento} {emoji}");
            }
            catch (Exception ex)
            {
                Log($"[ANALISE] ERRO ticket #{codTicket}: {ex.Message}");
                _monitor.LogException(LogCategory.Tickets, ex,    // ← ADD
                    $"AnalisarContextoCliente ticket #{codTicket}");
            }
        }

        public async Task<(bool Sucesso, string Mensagem)> SalvarCabecalhoTicketAsync(
    TicketChamadoCModel ticket,
    string usuarioQueSalvou)
        {
            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();

            string usuario = (usuarioQueSalvou ?? "").Trim().ToUpper();
            var responsavelAnterior = await ResponsavelAtualAsync(conn, ticket.Codigo);

            using var cmdUpdate = new SqlCommand(@"
UPDATE TicketChamadoC
SET
    CodCliente = @CodCliente,
    Assunto = @Assunto,
    ObservacaoCliente = @ObservacaoCliente,
    UsuarioAbertura = @UsuarioAbertura,
    CodSituacao = @Situacao,
    CodSetor = @CodSetor,
    CodTipo = @CodTipo,
    Prioridade = @Prioridade,
    DataHoraTransferencia = CASE
        WHEN UPPER(LTRIM(RTRIM(ISNULL(Usuario, '')))) <> UPPER(LTRIM(RTRIM(ISNULL(@Usuario, ''))))
        THEN GETDATE() ELSE DataHoraTransferencia END,
    Usuario = @Usuario,
    Versao = @Versao,
    UsuarioUltimaGravacao = @UsuarioQueSalvou,
    DataHoraUltimaGravacao = GETDATE(),
    Novo = CASE
    -- Responsável é o mesmo que está salvando → não novo
    WHEN UPPER(@UsuarioQueSalvou) = UPPER(@Usuario) THEN 'N'
    -- Mudou o responsável para outro atendente interno → NOVO para o novo responsável
    WHEN UPPER(@UsuarioQueSalvou) NOT IN ('WHATSAPP','CLIENTE','BOT','SISTEMA','NOVO')
     AND UPPER(@Usuario) NOT IN ('WHATSAPP','CLIENTE','BOT','SISTEMA','NOVO')
     AND UPPER(@UsuarioQueSalvou) <> UPPER(@Usuario) THEN 'S'
    ELSE 'N'
END
WHERE Codigo = @Id AND CodEmp = @CodEmp", conn);

            AddCodEmp(cmdUpdate);
            cmdUpdate.Parameters.AddWithValue("@Id", ticket.Codigo);
            AddCodEmp(cmdUpdate);
            cmdUpdate.Parameters.AddWithValue("@CodCliente", ticket.CodCliente);
            AddCodEmp(cmdUpdate);
            cmdUpdate.Parameters.AddWithValue("@Assunto", ticket.Assunto ?? "");
            AddCodEmp(cmdUpdate);
            cmdUpdate.Parameters.AddWithValue("@ObservacaoCliente", ticket.ObservacaoCliente ?? "");
            AddCodEmp(cmdUpdate);
            cmdUpdate.Parameters.AddWithValue("@Situacao", ticket.CodSituacao);
            AddCodEmp(cmdUpdate);
            cmdUpdate.Parameters.AddWithValue("@CodSetor", ticket.CodSetor);
            AddCodEmp(cmdUpdate);
            cmdUpdate.Parameters.AddWithValue("@CodTipo", ticket.CodTipo);
            AddCodEmp(cmdUpdate);
            cmdUpdate.Parameters.AddWithValue("@Prioridade", ticket.Prioridade <= 0 ? 2 : ticket.Prioridade);
            AddCodEmp(cmdUpdate);
            cmdUpdate.Parameters.AddWithValue("@Usuario", ticket.Usuario ?? "");
            AddCodEmp(cmdUpdate);
            cmdUpdate.Parameters.AddWithValue("@Versao", ticket.Versao ?? "");
            AddCodEmp(cmdUpdate);
            cmdUpdate.Parameters.AddWithValue("@UsuarioQueSalvou", usuario);
            cmdUpdate.Parameters.AddWithValue("@UsuarioAbertura", ticket.UsuarioAbertura ?? "");

            await cmdUpdate.ExecuteNonQueryAsync();
            await PropagarObservacaoClienteAsync(ticket.CodCliente, ticket.ObservacaoCliente);

            // Transferiu para outro atendente: a IA deixa um resumo da conversa como nota interna (segundo plano)
            _resumoTransf.TalvezResumir(ticket.Codigo, CodEmpAtual, responsavelAnterior, ticket.Usuario, usuario, ticket.CodSituacao);

            return (true, "Ticket salvo com sucesso.");
        }

        public async Task<(int Total, int UltimoCodigo, int Edicoes)> ResumoHistoricoAsync(int id)
        {
            using var con = new SqlConnection(_conn);
            await con.OpenAsync();
            // Edicoes: muda quando o cliente edita, apaga ou reage a uma mensagem que já está na tela
            using var cmd = new SqlCommand(@"
        SELECT COUNT(1), ISNULL(MAX(Codigo),0),
               ISNULL(CHECKSUM_AGG(CASE WHEN Alterado = 'S' OR MensagemExcluida = 'S' OR ReacaoCliente IS NOT NULL
                                        THEN CHECKSUM(Codigo, Alterado, MensagemExcluida, ReacaoCliente, DATALENGTH(Anotacao), Anotacao) END), 0)
        FROM TicketChamadoD
        WHERE CodEmp = @CodEmp
          AND CodTicketChamadoC = @Id
          AND ISNULL(StatusWhatsApp,'') <> 'ia_processing'", con);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@Id", id);
            using var rd = await cmd.ExecuteReaderAsync();
            await rd.ReadAsync();
            return (rd.GetInt32(0), rd.GetInt32(1), rd.GetInt32(2));
        }

        /// <summary>Mensagens editadas/apagadas/com reação do ticket (só o necessário para atualizar a tela aberta).</summary>
        public async Task<List<(int Codigo, string Anotacao, string Alterado, string MensagemExcluida, string ReacaoCliente)>> BuscarEdicoesHistoricoAsync(int id)
        {
            var lista = new List<(int, string, string, string, string)>();
            using var con = new SqlConnection(_conn);
            await con.OpenAsync();
            using var cmd = new SqlCommand(@"
        SELECT Codigo, ISNULL(Anotacao,''), ISNULL(Alterado,'N'), ISNULL(MensagemExcluida,'N'), ISNULL(ReacaoCliente,'')
        FROM TicketChamadoD
        WHERE CodEmp = @CodEmp
          AND CodTicketChamadoC = @Id
          AND (Alterado = 'S' OR MensagemExcluida = 'S' OR ReacaoCliente IS NOT NULL)", con);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@Id", id);
            using var rd = await cmd.ExecuteReaderAsync();
            while (await rd.ReadAsync())
                lista.Add((rd.GetInt32(0), rd.GetString(1), rd.GetString(2), rd.GetString(3), rd.GetString(4)));
            return lista;
        }

        public async Task MarcarLidoNoWhatsAppAsync(int codTicket, int codInstancia)
        {
            try
            {
                // Busca o waid da última mensagem do cliente não lida
                string? waid = null;

                using var con = new SqlConnection(_conn);
                await con.OpenAsync();

                using var cmd = new SqlCommand(@"
            SELECT TOP 1 WaidWhatsApp
            FROM TicketChamadoD
            WHERE CodEmp = @CodEmp
              AND CodTicketChamadoC = @CodTicket
              AND ISNULL(EnvioCliente, 'N') = 'S'
              AND WaidWhatsApp IS NOT NULL
              AND WaidWhatsApp <> ''
            ORDER BY DataHora DESC, Codigo DESC", con);

                AddCodEmp(cmd);
                cmd.Parameters.AddWithValue("@CodTicket", codTicket);
                var r = await cmd.ExecuteScalarAsync();

                if (r == null || r == DBNull.Value)
                    return;

                waid = r.ToString();

                var payload = new { waid, cod_instancia = codInstancia };
                var json = System.Text.Json.JsonSerializer.Serialize(payload);
                var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");

                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                await http.PostAsync("http://localhost:3333/marcar-lido", content);
            }
            catch
            {
                // Silencia erros — marcar lido é secundário, não pode travar o carregamento
            }
        }

        // ─────────────────────────────────────────────────────────────────────────────
        // Adicionar dentro da classe TicketService (TicketService.cs)
        // ─────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// "Criar Card no CRM" a partir do ticket do suporte.
        ///   • Card com a empresa, cliente, nome e WhatsApp do ticket, no funil escolhido
        ///     (Novo Lead, Contato Feito, Conversa Cliente...).
        ///   • Se o número já tem card ativo no comercial (mesma regra do WhatsApp), não duplica:
        ///     o resumo entra nesse card e o funil dele é mantido.
        ///   • O resumo do ticket vai SEMPRE como NOTA INTERNA (StatusWhatsApp = 'interno',
        ///     WhatsAppEnviado = 'S'): só o atendente vê, nunca é enviado ao cliente.
        ///   • Registra no ticket (nota interna) qual card foi aberto.
        /// </summary>
        public async Task<CardDoTicketResultado> CriarCardAPartirDoTicketAsync(
            int codTicket,
            string usuarioResponsavel,   // "NOVO" ou nome do atendente
            int empresa,
            string? funil = null,
            string? usuarioCriador = null)
        {
            var responsavel = string.IsNullOrWhiteSpace(usuarioResponsavel)
                ? "NOVO"
                : usuarioResponsavel.Trim().ToUpper();
            var criador = string.IsNullOrWhiteSpace(usuarioCriador)
                ? responsavel
                : usuarioCriador.Trim().ToUpper();
            var funilCard = string.IsNullOrWhiteSpace(funil) ? "RA" : funil.Trim().ToUpperInvariant();
            if (funilCard.Length > 5) funilCard = "RA";
            if (empresa <= 0) empresa = CodEmpAtual;

            const string LIMPA_WA =
                "REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(ISNULL(TelefoneWhatsApp,''),'(',''),')',''),'-',''),' ',''),'+',''),'.','')";
            const string LIMPA_CEL =
                "REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(ISNULL(Celular,''),'(',''),')',''),'-',''),' ',''),'+',''),'.','')";

            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();
            using var tx = conn.BeginTransaction();

            try
            {
                // ── 1. Cabeçalho do ticket ────────────────────────────────────────────
                string assunto, telefone, nomeCliente, contato, responsavelTicket;
                int codCliente;

                using (var cmd = new SqlCommand(@"
SELECT
    ISNULL(T.Assunto, ''),
    ISNULL(T.TelefoneWhatsApp, ''),
    ISNULL(NULLIF(LTRIM(RTRIM(C.Apelido)), ''), ISNULL(C.Nome, '')),
    ISNULL(T.CodCliente, 0),
    ISNULL(T.UsuarioAbertura, ''),
    ISNULL(T.Usuario, '')
FROM TicketChamadoC T
LEFT JOIN Cliente C ON C.Codigo = T.CodCliente AND C.CodEmp = T.CodEmp
WHERE T.Codigo = @Cod
  AND T.CodEmp = @Emp", conn, tx))
                {
                    cmd.Parameters.AddWithValue("@Cod", codTicket);
                    cmd.Parameters.AddWithValue("@Emp", empresa);
                    using var rd = await cmd.ExecuteReaderAsync();
                    if (!await rd.ReadAsync())
                        throw new Exception("Ticket não encontrado.");
                    assunto = rd.GetString(0).Trim();
                    telefone = rd.GetString(1).Trim();
                    nomeCliente = rd.GetString(2).Trim();
                    codCliente = rd.GetInt32(3);
                    contato = rd.GetString(4).Trim();
                    responsavelTicket = rd.GetString(5).Trim();
                }

                var temWhatsApp = new string(telefone.Where(char.IsDigit).ToArray()).Length >= 10;
                if (temWhatsApp) telefone = TelefoneBR.Normalizar(telefone);

                // ── 2. Número já tem card ativo? Usa ele (mesma regra do WhatsApp) ──────
                int codCard = 0;
                string funilExistente = "";
                if (temWhatsApp)
                {
                    var variantes = TelefoneBR.GerarVariantes(telefone);
                    if (variantes.Count > 0)
                    {
                        var pTel = variantes.Select((_, i) => "@T" + i).ToList();
                        var inTel = string.Join(",", pTel);
                        using var cmd = new SqlCommand($@"
SELECT TOP 1 Codigo, ISNULL(Funil, '')
FROM CRMC
WHERE CodEmp = @Emp
  AND ({LIMPA_WA} IN ({inTel}) OR {LIMPA_CEL} IN ({inTel}))
  AND (
        UPPER(ISNULL(Status,'')) NOT IN ('FECHADO','CONCLUIDO','PERDIDO','FINALIZADO','CANCELADO')
        OR DataHoraUltimaGravacao >= DATEADD(HOUR, -24, GETDATE())
      )
ORDER BY Codigo DESC", conn, tx);
                        cmd.Parameters.AddWithValue("@Emp", empresa);
                        for (int i = 0; i < variantes.Count; i++) cmd.Parameters.AddWithValue(pTel[i], variantes[i]);
                        using var rd = await cmd.ExecuteReaderAsync();
                        if (await rd.ReadAsync())
                        {
                            codCard = rd.GetInt32(0);
                            funilExistente = rd.GetString(1).Trim();
                        }
                    }
                }
                var reaproveitado = codCard > 0;

                // ── 3. Resumo do ticket (últimas 30 mensagens, em ordem) ────────────────
                var linhas = new List<string>();
                using (var cmd = new SqlCommand(@"
SELECT X.Usuario, X.Anotacao, X.DataHora, X.EnvioCliente, X.Interno, X.TemImagem, X.TemAudio, X.TemVideo
FROM (
    SELECT TOP 30
        ISNULL(Usuario, '') AS Usuario,
        ISNULL(Anotacao, '') AS Anotacao,
        DataHora,
        ISNULL(EnvioCliente, 'N') AS EnvioCliente,
        ISNULL(Interno, 'N') AS Interno,
        CASE WHEN Imagem IS NOT NULL THEN 1 ELSE 0 END AS TemImagem,
        CASE WHEN Audio IS NOT NULL THEN 1 ELSE 0 END AS TemAudio,
        CASE WHEN Video IS NOT NULL THEN 1 ELSE 0 END AS TemVideo,
        Codigo
    FROM TicketChamadoD
    WHERE CodEmp = @Emp
      AND CodTicketChamadoC = @Cod
      AND ISNULL(MensagemExcluida, 'N') = 'N'
      AND ISNULL(StatusWhatsApp, '') NOT IN ('ia_processing')
      AND ISNULL(Anotacao, '') NOT LIKE 'Celular WhatsApp:%'
      AND (ISNULL(Anotacao, '') <> '' OR Imagem IS NOT NULL OR Audio IS NOT NULL OR Video IS NOT NULL)
    ORDER BY DataHora DESC, Codigo DESC
) X
ORDER BY X.DataHora ASC, X.Codigo ASC", conn, tx))
                {
                    cmd.Parameters.AddWithValue("@Emp", empresa);
                    cmd.Parameters.AddWithValue("@Cod", codTicket);
                    using var rd = await cmd.ExecuteReaderAsync();
                    while (await rd.ReadAsync())
                    {
                        var deCliente = rd.GetString(3) == "S";
                        var origem = deCliente
                            ? (string.IsNullOrWhiteSpace(contato) ? "Cliente" : contato)
                            : (string.IsNullOrWhiteSpace(rd.GetString(0)) ? "Suporte" : rd.GetString(0).Trim());
                        if (rd.GetString(4) == "S") origem += " (nota interna)";
                        var texto = rd.GetString(1).Trim();
                        if (texto.Length == 0)
                            texto = rd.GetInt32(6) == 1 ? "[áudio]" : rd.GetInt32(7) == 1 ? "[vídeo]" : "[arquivo/imagem]";
                        if (texto.Length > 400) texto = texto[..400] + "...";
                        linhas.Add($"[{rd.GetDateTime(2):dd/MM HH:mm}] {origem}: {texto}");
                    }
                }

                var cab = new StringBuilder();
                cab.AppendLine("🔒 NOTA INTERNA — resumo do suporte (não é enviado ao cliente)");
                cab.AppendLine($"Ticket #{codTicket}: {(string.IsNullOrWhiteSpace(assunto) ? "(sem assunto)" : assunto)}");
                if (codCliente > 0) cab.AppendLine($"Cliente: {codCliente} - {nomeCliente}");
                if (!string.IsNullOrWhiteSpace(contato) && !contato.Equals(nomeCliente, StringComparison.OrdinalIgnoreCase))
                    cab.AppendLine($"Contato: {contato}");
                if (temWhatsApp) cab.AppendLine($"WhatsApp: {telefone}");
                if (!string.IsNullOrWhiteSpace(responsavelTicket)) cab.AppendLine($"Responsável no suporte: {responsavelTicket}");
                cab.AppendLine($"Enviado ao comercial por: {criador}");
                cab.AppendLine();
                cab.Append(linhas.Count > 0
                    ? "📋 Conversa no suporte:\n" + string.Join("\n", linhas)
                    : "📋 Ticket sem histórico de mensagens.");
                var resumo = cab.ToString();

                // ── 4. Cria o card (quando não havia um ativo) ──────────────────────────
                if (!reaproveitado)
                {
                    // Nome do card: cliente do cadastro; senão o contato do WhatsApp; senão o assunto
                    var descricaoCard = !string.IsNullOrWhiteSpace(nomeCliente) ? nomeCliente
                                      : !string.IsNullOrWhiteSpace(contato) && !contato.Equals("WHATSAPP", StringComparison.OrdinalIgnoreCase) ? contato
                                      : !string.IsNullOrWhiteSpace(assunto) ? assunto
                                      : telefone;
                    if (descricaoCard.Length > 150) descricaoCard = descricaoCard[..150];
                    var nomeClienteCard = nomeCliente.Length > 150 ? nomeCliente[..150] : nomeCliente;

                    using var cmd = new SqlCommand(@"
INSERT INTO CRMC
(
    Descricao, CodCliente, NomeCliente,
    Telefone, Celular, TelefoneWhatsApp,
    Whats, Ligacao, Telegram,
    DataCriacao, DataHoraUltimaGravacao, UsuarioUltimaGravacao,
    UsuarioCard, Status, Funil,
    Novo, CodEmp
)
OUTPUT INSERTED.Codigo
VALUES
(
    @Descricao, @CodCliente, @NomeCliente,
    NULL, @Telefone, @Telefone,
    @Whats, 'N', 'N',
    GETDATE(), GETDATE(), @Criador,
    @Usuario, 'ABERTO', @Funil,
    'S', @Emp
)", conn, tx);
                    cmd.Parameters.AddWithValue("@Descricao", descricaoCard);
                    cmd.Parameters.Add("@CodCliente", SqlDbType.Int).Value =
                        codCliente > 0 ? codCliente : DBNull.Value;
                    cmd.Parameters.Add("@NomeCliente", SqlDbType.VarChar, 150).Value =
                        string.IsNullOrWhiteSpace(nomeClienteCard) ? DBNull.Value : nomeClienteCard;
                    cmd.Parameters.Add("@Telefone", SqlDbType.VarChar, 20).Value =
                        temWhatsApp ? telefone : DBNull.Value;
                    cmd.Parameters.AddWithValue("@Whats", temWhatsApp ? "S" : "N");
                    cmd.Parameters.AddWithValue("@Criador", criador);
                    cmd.Parameters.AddWithValue("@Usuario", responsavel);
                    cmd.Parameters.AddWithValue("@Funil", funilCard);
                    cmd.Parameters.AddWithValue("@Emp", empresa);

                    codCard = Convert.ToInt32(await cmd.ExecuteScalarAsync());
                }
                else
                {
                    // Card já ativo: só avisa o responsável (mantém funil e responsável)
                    using var cmd = new SqlCommand(@"
UPDATE CRMC
SET Novo = 'S',
    DataHoraUltimaGravacao = GETDATE(),
    UsuarioUltimaGravacao = @Criador,
    CodCliente = CASE WHEN ISNULL(CodCliente, 0) = 0 AND @CodCliente > 0 THEN @CodCliente ELSE CodCliente END
WHERE Codigo = @Cod AND CodEmp = @Emp", conn, tx);
                    cmd.Parameters.AddWithValue("@Criador", criador);
                    cmd.Parameters.AddWithValue("@CodCliente", codCliente);
                    cmd.Parameters.AddWithValue("@Cod", codCard);
                    cmd.Parameters.AddWithValue("@Emp", empresa);
                    await cmd.ExecuteNonQueryAsync();
                }

                // ── 5. Resumo como NOTA INTERNA no card (nunca vai para o WhatsApp) ─────
                using (var cmd = new SqlCommand(@"
INSERT INTO CRMAnotacao
(
    CodEmp, CodCRMC, DataHora, Anotacao, Funil, Usuario,
    LidoCliente, LidoSuporte, Alterado, MensagemExcluida,
    EnvioCliente, StatusWhatsApp, WhatsAppEnviado
)
VALUES
(
    @Emp, @Cod, GETDATE(), @Texto, @Funil, @Usuario,
    'N', 'N', 'N', 'N',
    'N', 'interno', 'S'
)", conn, tx))
                {
                    cmd.Parameters.AddWithValue("@Emp", empresa);
                    cmd.Parameters.AddWithValue("@Cod", codCard);
                    cmd.Parameters.AddWithValue("@Texto", resumo);
                    cmd.Parameters.AddWithValue("@Funil", reaproveitado ? funilExistente : funilCard);
                    cmd.Parameters.AddWithValue("@Usuario", criador);
                    await cmd.ExecuteNonQueryAsync();
                }

                // ── 6. Registra no ticket (nota interna, também não vai para o cliente) ─
                using (var cmd = new SqlCommand(@"
INSERT INTO TicketChamadoD
(CodEmp, CodTicketChamadoC, Anotacao, DataHora, Usuario,
 LidoSuporte, EnvioCliente, StatusWhatsApp, WhatsAppEnviado, Interno, MensagemExcluida)
VALUES
(@Emp, @Cod, @Texto, GETDATE(), @Usuario,
 'S', 'N', 'interno', 'S', 'S', 'N')", conn, tx))
                {
                    cmd.Parameters.AddWithValue("@Emp", empresa);
                    cmd.Parameters.AddWithValue("@Cod", codTicket);
                    cmd.Parameters.AddWithValue("@Usuario", criador);
                    cmd.Parameters.AddWithValue("@Texto", reaproveitado
                        ? $"👤 Resumo enviado para o card #{codCard} do CRM (já estava ativo no comercial)."
                        : $"👤 Card #{codCard} criado no CRM — {NomeFunilCard(funilCard)} (responsável: {responsavel}).");
                    await cmd.ExecuteNonQueryAsync();
                }

                tx.Commit();

                _monitor.Log(LogCategory.CRM, LogSeverity.Success,
                    reaproveitado
                        ? $"Resumo do ticket #{codTicket} adicionado ao card ativo #{codCard}"
                        : $"Card CRM #{codCard} criado a partir do ticket #{codTicket}",
                    $"responsavel={responsavel} funil={funilCard} criador={criador}");

                return new CardDoTicketResultado(codCard, reaproveitado, reaproveitado ? funilExistente : funilCard);
            }
            catch (Exception ex)
            {
                try { tx.Rollback(); } catch { }
                _monitor.LogException(LogCategory.CRM, ex,
                    $"CriarCardAPartirDoTicketAsync ticket #{codTicket} responsavel={responsavel}");
                throw;
            }
        }

        private static string NomeFunilCard(string funil) => funil.Trim().ToUpperInvariant() switch
        {
            "RA" => "Novo Lead",
            "EP" => "Contato Feito",
            "FU" => "Qualificado",
            "NO" => "Nutrição",
            "PF" => "Pendente Fechamento",
            "IM" => "Implantação",
            "CC" => "Conversa Cliente",
            "SC" => "Sem Contato",
            var f => f
        };

        /// <summary>
        /// Quando o atendente vincula manualmente um cliente a um ticket de WhatsApp,
        /// propaga o vínculo para todos os tickets antigos do mesmo número
        /// e grava o celular no cadastro do cliente, se estiver vazio.
        /// </summary>
        public async Task PropagarClientePorTelefoneAsync(int codTicket, int codCliente)
        {
            if (codTicket <= 0 || codCliente <= 0) return;

            using var con = new SqlConnection(_conn);
            await con.OpenAsync();

            string telefone = "";
            using (var cmd = new SqlCommand(
                "SELECT ISNULL(TelefoneWhatsApp,'') FROM TicketChamadoC WHERE Codigo = @Cod AND CodEmp = @CodEmp", con))
            {
                AddCodEmp(cmd);
                cmd.Parameters.AddWithValue("@Cod", codTicket);
                telefone = (await cmd.ExecuteScalarAsync())?.ToString() ?? "";
            }

            if (string.IsNullOrWhiteSpace(telefone)) return;

            // Variantes só para BUSCAR. O valor gravado permanece intocado.
            var variantes = GerarVariantesTelefone(SoDigitos(telefone));
            if (!variantes.Any()) return;

            var pn = variantes.Select((_, i) => "@T" + i).ToList();

            // 1. Vincula tickets órfãos com o mesmo número
            using (var cmdUpd = new SqlCommand($@"
    UPDATE TicketChamadoC
    SET CodCliente = @CodCliente
    WHERE CodEmp = @CodEmp
      AND ISNULL(CodCliente,0) <> @CodCliente
      AND REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(
              ISNULL(TelefoneWhatsApp,''),
          '(',''),')',''),'-',''),' ',''),'+','')
          IN ({string.Join(",", pn)})", con))
            {
                AddCodEmp(cmdUpd);
                cmdUpd.Parameters.AddWithValue("@CodCliente", codCliente);

                for (int i = 0; i < variantes.Count; i++)
                {
                    cmdUpd.Parameters.AddWithValue(pn[i], variantes[i]);
                }

                var n = await cmdUpd.ExecuteNonQueryAsync();
                Log($"[VINCULO] {n} ticket(s) vinculados ao cliente {codCliente} pelo telefone {telefone}");
            }

            // 2. REMOVIDO: o UPDATE que reescrevia TelefoneWhatsApp com o número
            //    normalizado. Ele destruía o JID real da conversa e as respostas
            //    passavam a não chegar. As variantes já cobrem a busca.

            using (var cmdAtual = new SqlCommand(@"
    UPDATE TicketChamadoC
    SET CodCliente = @CodCliente
    WHERE CodEmp = @CodEmp
      AND Codigo = @CodTicket", con))
            {
                AddCodEmp(cmdAtual);
                cmdAtual.Parameters.AddWithValue("@CodCliente", codCliente);
                cmdAtual.Parameters.AddWithValue("@CodTicket", codTicket);
                await cmdAtual.ExecuteNonQueryAsync();
            }

            // 3. Grava o celular no cadastro só se estiver vazio
            using (var cmdCli = new SqlCommand(@"
        UPDATE Cliente
        SET Celular = @Celular
        WHERE Codigo = @CodCliente
          AND CodEmp = @CodEmp
          AND LTRIM(RTRIM(ISNULL(Celular,''))) = ''", con))
            {
                AddCodEmp(cmdCli);
                cmdCli.Parameters.AddWithValue("@CodCliente", codCliente);
                AddCodEmp(cmdCli);
                cmdCli.Parameters.AddWithValue("@Celular", SoDigitos(telefone));
                await cmdCli.ExecuteNonQueryAsync();
            }
        }

        /// <summary>
        /// Retorna o JID real da conversa: o número que o WhatsApp de fato usa.
        /// Fonte de verdade = última mensagem RECEBIDA do cliente neste ticket.
        /// Fallback = dígitos crus do cabeçalho. NUNCA normaliza:
        /// normalizar aqui gera número inexistente e a resposta não chega.
        /// </summary>
        private async Task<string> ObterJidDestinoAsync(
            SqlConnection conn, int codTicket, string? telefoneCabecalho)
        {
            using (var cmd = new SqlCommand(@"
SELECT TOP 1 TelefoneWhatsApp
FROM TicketChamadoD
WHERE CodEmp = @CodEmp
  AND CodTicketChamadoC = @Cod
  AND ISNULL(EnvioCliente,'N') = 'S'
  AND ISNULL(TelefoneWhatsApp,'') <> ''
ORDER BY DataHora DESC, Codigo DESC", conn))
            {
                AddCodEmp(cmd);
                cmd.Parameters.AddWithValue("@Cod", codTicket);
                var r = await cmd.ExecuteScalarAsync();
                var jid = SoDigitos(r?.ToString());
                if (jid.Length >= 12) return jid;
            }

            return SoDigitos(telefoneCabecalho);
        }

        public async Task<List<MensagemPresaModel>> BuscarMensagensPresasAsync(string usuario)
        {
            var lista = new List<MensagemPresaModel>();

            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();

            using var cmd = new SqlCommand(@"
SELECT
    D.Codigo,
    D.CodTicketChamadoC,
    D.Anotacao,
    D.StatusWhatsApp,
    ISNULL(C.Assunto, '') AS NomeCliente,
    ISNULL(D.MotivoErroEnvio, '') AS MotivoErroEnvio
FROM TicketChamadoD D
INNER JOIN TicketChamadoC C ON C.Codigo = D.CodTicketChamadoC AND C.CodEmp = D.CodEmp
WHERE D.CodEmp = @CodEmp
  AND UPPER(ISNULL(D.Usuario, '')) = @Usuario
  AND ISNULL(D.EnvioCliente, 'N') = 'N'
  AND ISNULL(D.StatusWhatsApp, '') NOT IN (
        'sent', 'sent_external', 'read', 'delivered',
        'deleted', 'edited', 'interno', 'ia_processing',
        'descartado', 'pending', 'transcrevendo', 'transcricao_erro'
      )
  AND ISNULL(D.MensagemExcluida, 'N') = 'N'
  AND D.DataHora <= DATEADD(MINUTE, -2, GETDATE())
  AND D.DataHora >= DATEADD(HOUR, -24, GETDATE())
  AND ISNULL(C.CodSituacao, 1) <> 3
  AND ISNULL(C.CodSetor, 1) = 1
  AND ISNULL(C.CodSituacao, 1) = 1
  AND D.TelefoneWhatsApp IS NOT NULL
  AND (                                          -- ✅ filtro de tipo
      (D.CodTipo = 1 AND D.ChatTipo = 'user')
      OR
      (D.CodTipo = 5 AND D.ChatInterno IS NULL)
  )
ORDER BY D.DataHora ASC", conn);

            AddCodEmp(cmd);
            cmd.Parameters.Add("@Usuario", SqlDbType.VarChar, 100).Value = usuario;

            using var rd = await cmd.ExecuteReaderAsync();
            while (await rd.ReadAsync())
            {
                lista.Add(new MensagemPresaModel
                {
                    Codigo = rd.GetInt32(0),
                    CodTicketChamadoC = rd.GetInt32(1),
                    Anotacao = rd.IsDBNull(2) ? "" : rd.GetString(2),
                    StatusWhatsApp = rd.IsDBNull(3) ? "" : rd.GetString(3),
                    NomeCliente = rd.IsDBNull(4) ? "" : rd.GetString(4),
                    MotivoErroEnvio = rd.IsDBNull(5) ? "" : rd.GetString(5)
                });
            }

            return lista;
        }

        /// <summary>
        /// Busca contatos WhatsApp já usados anteriormente (nome + telefone),
        /// independente de cliente vinculado. Usado no dropdown de novo ticket.
        /// </summary>
        public async Task<List<WhatsAppContatoDto>> BuscarContatosWhatsAppGlobaisAsync(int codCliente = 0, string? termoBusca = null)
        {
            var lista = new List<WhatsAppContatoDto>();
            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();

            using var cmd = new SqlCommand(@"
        SELECT
            ISNULL(NULLIF(LTRIM(RTRIM(UsuarioAbertura)),''), 'Contato') AS Nome,
            TelefoneWhatsApp
        FROM TicketChamadoC
        WHERE CodEmp = @CodEmp
          AND ISNULL(TelefoneWhatsApp,'') <> ''
          AND (@CodCliente = 0 OR CodCliente = @CodCliente)
          AND LTRIM(RTRIM(ISNULL(UsuarioAbertura,''))) <> ''
          AND NOT EXISTS (
              SELECT 1 FROM Usuario U
              WHERE U.CodEmp = @CodEmp
                AND UPPER(LTRIM(RTRIM(U.Usuario)))
                    = UPPER(LTRIM(RTRIM(TicketChamadoC.UsuarioAbertura)))
                AND ISNULL(U.Inativo,'N') = 'N'
                AND ISNULL(U.Help,'N') = 'S'
          )
          AND (
              @Termo = ''
              OR LTRIM(RTRIM(ISNULL(UsuarioAbertura,''))) LIKE @Busca
              OR TelefoneWhatsApp LIKE @Busca
          )
          AND Codigo = (
              SELECT MAX(T2.Codigo)
              FROM TicketChamadoC T2
              WHERE T2.CodEmp = TicketChamadoC.CodEmp
                AND T2.TelefoneWhatsApp = TicketChamadoC.TelefoneWhatsApp
                AND (@CodCliente = 0 OR T2.CodCliente = @CodCliente)
          )
        ORDER BY Nome", conn);

            AddCodEmp(cmd);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@CodCliente", codCliente);
            var termo = (termoBusca ?? "").Trim();
            cmd.Parameters.AddWithValue("@Termo", termo);
            cmd.Parameters.AddWithValue("@Busca", "%" + termo + "%");

            using var rd = await cmd.ExecuteReaderAsync();
            while (await rd.ReadAsync())
                lista.Add(new WhatsAppContatoDto
                {
                    Nome = rd[0]?.ToString() ?? "",
                    Telefone = rd[1]?.ToString() ?? ""
                });

            return lista;
        }

        public async Task<int> CriarClienteRapidoAsync(string nome)
        {
            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();

            using var cmd = new SqlCommand(@"
        INSERT INTO Cliente (CodEmp, Nome, Apelido)
        OUTPUT INSERTED.Codigo
        VALUES (@CodEmp, @Nome, @Nome)", conn);

            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@Nome", nome.Trim());

            return Convert.ToInt32(await cmd.ExecuteScalarAsync());
        }

        public async Task<List<ClienteModel>> BuscarClientesComTelefoneAsync(string termo)
        {
            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();

            var termoLimpo = (termo ?? "").Trim();
            var termoSoDigitos = new string(termoLimpo.Where(char.IsDigit).ToArray());

            // Remove formatação para comparar só dígitos (cobre "(73) 99990-2958", "+55 73 ...", etc.)
            static string Limpa(string col) =>
                $"REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(ISNULL({col},''),' ',''),'-',''),'(',''),')',''),'+',''),'.','')";

            // Telefone completo (10+ dígitos): compara com TODAS as formas do número
            // (com/sem 55, com/sem o 9) — igual o webhook do WhatsApp faz.
            var variantes = termoSoDigitos.Length >= 10
                ? TelefoneBR.GerarVariantes(termoSoDigitos)
                : new List<string>();

            string filtroTelefone;
            if (variantes.Count > 0)
            {
                var pV = string.Join(",", variantes.Select((_, i) => "@V" + i));
                filtroTelefone = $@"
        OR {Limpa("C.Celular")}  IN ({pV})
        OR {Limpa("C.Telefone")} IN ({pV})
        -- celular salvo sem DDD (8 ou 9 dígitos): compara o final do número
        OR (LEN({Limpa("C.Celular")})  BETWEEN 8 AND 9 AND RIGHT({Limpa("C.Celular")}, 8)  = @Fim8)
        OR (LEN({Limpa("C.Telefone")}) BETWEEN 8 AND 9 AND RIGHT({Limpa("C.Telefone")}, 8) = @Fim8)
        -- número já usado em ticket deste cliente (vínculo feito manualmente)
        OR EXISTS (
            SELECT 1 FROM TicketChamadoC T
            WHERE T.CodEmp = C.CodEmp
              AND T.CodCliente = C.Codigo
              AND {Limpa("T.TelefoneWhatsApp")} IN ({pV})
        )";
            }
            else
            {
                filtroTelefone = $@"
        OR {Limpa("C.Celular")}  LIKE @BuscaDigitos
        OR {Limpa("C.Telefone")} LIKE @BuscaDigitos
        OR EXISTS (
            SELECT 1 FROM TicketChamadoC T
            WHERE T.CodEmp = C.CodEmp
              AND T.CodCliente = C.Codigo
              AND {Limpa("T.TelefoneWhatsApp")} LIKE @BuscaDigitos
        )";
            }

            var cmd = new SqlCommand($@"
SELECT TOP 15
    C.Codigo,
    ISNULL(NULLIF(LTRIM(RTRIM(C.Apelido)),''), ISNULL(C.Nome,'')) AS NomeExibicao
FROM Cliente C
WHERE C.CodEmp = @CodEmp
  -- ignora cadastros cujo nome é só um número de telefone (criados por engano)
  AND ISNULL(C.Nome,'') LIKE '%[^0-9 ()+.-]%'
  AND (
        C.Nome LIKE @Busca
        OR C.Apelido LIKE @Busca
        OR CAST(C.Codigo AS VARCHAR(20)) = @Termo
        {filtroTelefone}
        OR EXISTS (
            SELECT 1 FROM TicketChamadoC T
            WHERE T.CodEmp = C.CodEmp
              AND T.CodCliente = C.Codigo
              AND ISNULL(T.UsuarioAbertura,'') LIKE @Busca
              AND ISNULL(T.TelefoneWhatsApp,'') <> ''
        )
  )
ORDER BY
    CASE WHEN ISNULL(C.ClienteMensalista,'N') = 'S' THEN 0 ELSE 1 END,
    ISNULL(NULLIF(LTRIM(RTRIM(C.Apelido)),''), ISNULL(C.Nome,''))", conn);

            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@Busca", "%" + termoLimpo + "%");
            cmd.Parameters.AddWithValue("@Termo", termoLimpo);
            cmd.Parameters.AddWithValue("@BuscaDigitos",
                string.IsNullOrWhiteSpace(termoSoDigitos) ? "%" + termoLimpo + "%" : "%" + termoSoDigitos + "%");
            cmd.Parameters.AddWithValue("@Fim8", termoSoDigitos.Length >= 8 ? termoSoDigitos[^8..] : "");
            for (int i = 0; i < variantes.Count; i++)
                cmd.Parameters.AddWithValue("@V" + i, variantes[i]);

            var resultado = new List<ClienteModel>();

            using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                resultado.Add(new ClienteModel
                {
                    Codigo = reader.GetInt32(0),
                    Nome = reader.IsDBNull(1) ? "" : reader.GetString(1)
                });
            }

            return resultado;
        }

        public async Task SalvarCelularClienteAsync(int codCliente, string celular)
        {
            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();

            using var cmd = new SqlCommand(@"
        UPDATE Cliente
        SET Celular = @Celular,
            DataHoraUltimaGravacao = GETDATE(),
            UsuarioUltimaGravacao = @Usuario
        WHERE Codigo = @CodCliente
          AND CodEmp = @CodEmp
          -- só preenche quando o cliente ainda não tem celular:
          -- o número de um contato/funcionário não pode apagar o celular principal da empresa
          AND ISNULL(LTRIM(RTRIM(Celular)), '') = ''", conn);

            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@CodCliente", codCliente);
            cmd.Parameters.AddWithValue("@Celular", celular.Trim());
            cmd.Parameters.AddWithValue("@Usuario", _state.CurrentUser ?? "HELP");

            await cmd.ExecuteNonQueryAsync();
        }

        private static string SoDigitos(string? s) =>
            new string((s ?? "").Where(char.IsDigit).ToArray());

        //public async Task AplicarAssuntoSugeridoAsync(int codTicket, string novoAssunto)
        //{
        //    using var con = new SqlConnection(_conn);
        //    await con.OpenAsync();
        //    using var cmd = new SqlCommand(@"
        //UPDATE TicketChamadoC
        //SET Assunto = @Assunto,
        //    AssuntoSugeridoStatus = 'aplicado'
        //WHERE Codigo = @CodTicket AND CodEmp = @CodEmp", con);
        //    cmd.Parameters.AddWithValue("@CodTicket", codTicket);
        //    cmd.Parameters.AddWithValue("@Assunto", novoAssunto);
        //    await cmd.ExecuteNonQueryAsync();
        //}

        //public async Task IgnorarAssuntoSugeridoAsync(int codTicket)
        //{
        //    using var con = new SqlConnection(_conn);
        //    await con.OpenAsync();
        //    using var cmd = new SqlCommand(@"
        //UPDATE TicketChamadoC
        //SET AssuntoSugeridoStatus = 'ignorado'
        //WHERE Codigo = @CodTicket AND CodEmp = @CodEmp", con);
        //    cmd.Parameters.AddWithValue("@CodTicket", codTicket);
        //    await cmd.ExecuteNonQueryAsync();
        //}

        public async Task<Dictionary<int, List<string>>> ObterVisualizadoresTodosAsync()
        {
            var mapa = new Dictionary<int, List<string>>();
            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();

            using (var cmdLimpar = new SqlCommand(@"
        UPDATE Usuario SET TicketVisualizando=NULL, DataHoraVisualizando=NULL
        WHERE CodEmp = @CodEmp
          AND TicketVisualizando IS NOT NULL
          AND DataHoraVisualizando < DATEADD(SECOND,-45,GETDATE())", conn))
            {
                AddCodEmp(cmdLimpar);
                await cmdLimpar.ExecuteNonQueryAsync();
            }

            using var cmd = new SqlCommand(@"
        SELECT TicketVisualizando, LTRIM(RTRIM(Usuario))
        FROM Usuario
        WHERE CodEmp = @CodEmp
          AND TicketVisualizando IS NOT NULL
          AND ISNULL(Inativo,'N')='N'
        ORDER BY Usuario", conn);
            AddCodEmp(cmd);

            using var rd = await cmd.ExecuteReaderAsync();
            while (await rd.ReadAsync())
            {
                var cod = rd.GetInt32(0);
                if (!mapa.TryGetValue(cod, out var l)) mapa[cod] = l = new List<string>();
                l.Add(rd.IsDBNull(1) ? "" : rd.GetString(1));
            }
            return mapa;
        }

        public async Task PropagarObservacaoClienteAsync(int codCliente, string? observacao)
        {
            if (codCliente <= 0) return;
            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();
            using var cmd = new SqlCommand(@"
        UPDATE TicketChamadoC
        SET ObservacaoCliente = @Obs
        WHERE CodEmp = @CodEmp AND CodCliente = @CodCliente
          AND ISNULL(ObservacaoCliente, '') <> ISNULL(@Obs, '')", conn);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@CodCliente", codCliente);
            cmd.Parameters.AddWithValue("@Obs", (observacao ?? "").Trim());
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task<string> BuscarObservacaoClienteAsync(int codCliente)
        {
            using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();
            using var cmd = new SqlCommand(@"
        SELECT TOP 1 ObservacaoCliente FROM TicketChamadoC
        WHERE CodEmp = @CodEmp AND CodCliente = @CodCliente
          AND NULLIF(LTRIM(RTRIM(ObservacaoCliente)), '') IS NOT NULL
        ORDER BY DataHoraUltimaGravacao DESC, Codigo DESC", conn);
            AddCodEmp(cmd);
            cmd.Parameters.AddWithValue("@CodCliente", codCliente);
            return (await cmd.ExecuteScalarAsync())?.ToString() ?? "";
        }
    }
}