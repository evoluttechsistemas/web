using System.Data;
using EvolutCRM.Helpers;
using EvolutCRM.Models;
using Microsoft.Data.SqlClient;

namespace EvolutCRM.Services
{
    /// <summary>Resultado do "Criar Ticket no Suporte" do card.</summary>
    public sealed record TicketDoCardResultado(int CodTicket, bool Reaproveitado);

    public partial class CardService
    {
        private readonly string _connection;
        private readonly UserState _userState;
        private readonly HealthMonitorService _monitor;

        public CardService(IConfiguration config, UserState userState, HealthMonitorService monitor)
        {
            _connection = config.GetConnectionString("Connection");
            _userState = userState;
            _monitor = monitor;
        }

        public async Task<CardModels?> GetCardAsync(int codigo, string usuario, int empresa)
        {
            usuario = usuario?.Trim().ToUpper() ?? "";
            empresa = empresa == 0 ? _userState.CurrentCompanyId : empresa;

            using var conn = new SqlConnection(_connection);
            await conn.OpenAsync();

            // 🔥 Adicionada coluna FaixaLead
            var sql = @"
SELECT Codigo, Descricao, CodCliente, NomeCliente, EmailCliente,
       Telefone, Celular, Whats, Ligacao, Telegram,
       DataCriacao, DataHoraUltimaGravacao, DataPrevisaoFechamento,
              UsuarioCard, Status, Funil, FaixaLead, TelefoneWhatsApp,
       ObservacaoCliente, ISNULL(CodInstanciaWhatsApp, 0) AS CodInstanciaWhatsApp,
       CASE WHEN Status = 'PERDIDO' THEN CONVERT(nvarchar(max), MotivoPerdido) END AS MotivoPerdido
FROM CRMC
WHERE Codigo = @Codigo 
  AND CodEmp = @Empresa";

            using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@Codigo", codigo);
            cmd.Parameters.AddWithValue("@Empresa", empresa);


            using var reader = await cmd.ExecuteReaderAsync();

            if (!await reader.ReadAsync())
                return null;

            return new CardModels
            {
                Codigo = reader.GetInt32(0),
                Descricao = reader.IsDBNull(1) ? "" : reader.GetString(1),
                CodCliente = reader.IsDBNull(2) ? 0 : reader.GetInt32(2),
                NomeCliente = reader.IsDBNull(3) ? "" : reader.GetString(3),
                Email = reader.IsDBNull(4) ? "" : reader.GetString(4),
                Telefone = reader.IsDBNull(5) ? "" : reader.GetString(5),
                Celular = reader.IsDBNull(6) ? "" : reader.GetString(6),
                WhatsApp = reader["Whats"].ToString() == "S",
                Ligacao = reader["Ligacao"].ToString() == "S",
                Telegram = reader["Telegram"].ToString() == "S",
                DataCriacao = GetDateSafe(reader, 10),
                DataAlteracao = reader.IsDBNull(11)
    ? (DateTime?)null
    : DateTime.SpecifyKind(reader.GetDateTime(11), DateTimeKind.Local),
                PrevisaoFechamento = GetDateSafe(reader, 12),
                Usuario = reader.IsDBNull(13) ? "" : reader.GetString(13),
                Status = reader.IsDBNull(14) ? "" : reader.GetString(14),
                MotivoPerdido = reader["MotivoPerdido"] as string,
                Funil = reader.IsDBNull(15) ? "" : reader.GetString(15),
                TelefoneWhatsApp = reader.IsDBNull(17) ? "" : reader.GetString(17),
                ObservacaoCliente = reader.IsDBNull(18) ? "" : reader.GetString(18),
                CodInstanciaWhatsApp = reader.GetInt32(19),
                FaixaLead = reader.IsDBNull(16) ? "" : reader.GetString(16).Trim().ToUpper()
            };
        }

        private DateTime? GetDateSafe(SqlDataReader reader, int index)
        {
            if (reader.IsDBNull(index)) return null;
            if (reader.GetValue(index) is DateTime dt) return dt;
            return DateTime.TryParse(reader.GetValue(index).ToString(), out var parsed) ? parsed : null;
        }

        public async Task<int> SaveCardAsync(CardModels card)
        {
            var perdido = string.Equals(card.Status?.Trim(), "PERDIDO", StringComparison.OrdinalIgnoreCase);
            var motivoPerdido = perdido && !string.IsNullOrWhiteSpace(card.MotivoPerdido)
                ? card.MotivoPerdido.Trim()
                : null;
            if (card.Codigo == 0 && perdido && motivoPerdido is null)
                throw new InvalidOperationException("Informe o motivo de perda antes de finalizar o card como Perdido.");

            var usuarioParaGravar = string.IsNullOrWhiteSpace(card.Usuario)
                ? _userState.CurrentUser.Trim().ToUpper()
                : card.Usuario.Trim().ToUpper();

            try
            {
                using var conn = new SqlConnection(_connection);
                await conn.OpenAsync();

                object previsao = card.PrevisaoFechamento == null
                    ? DBNull.Value
                    : card.PrevisaoFechamento;

                if (card.Codigo == 0)
                {
                    var colunaMotivo = motivoPerdido is null ? "" : ", MotivoPerdido";
                    var valorMotivo = motivoPerdido is null ? "" : ", @MotivoPerdido";
                    var sql = $@"
INSERT INTO CRMC 
(
    Descricao,
    CodCliente,
    NomeCliente,
    EmailCliente,
    Telefone,
    Celular,
    Whats,
    Ligacao,
    Telegram,
    DataCriacao,
    DataHoraUltimaGravacao,
    DataPrevisaoFechamento,
    DataFinalizacao,
    UsuarioCard,
    Status,
    Funil,
    TelefoneWhatsApp,
    ObservacaoCliente,
    CodEmp{colunaMotivo}
)
OUTPUT INSERTED.Codigo
VALUES 
(
    @Descricao,
    @CodCliente,
    @NomeCliente,
    @EmailCliente,
    @Telefone,
    @Celular,
    @Whats,
    @Ligacao,
    @Telegram,
    GETDATE(),
    GETDATE(),
    @DataPrevisaoFechamento,
    CASE 
        WHEN @Status IN ('CONCLUIDO', 'PERDIDO', 'FINALIZADO') 
        THEN GETDATE() 
        ELSE NULL 
    END,
    @Usuario,
    @Status,
    @Funil,
    @TelefoneWhatsApp,
    @ObservacaoCliente,
    @Empresa{valorMotivo}
);";

                    using var cmd = new SqlCommand(sql, conn);
                    BuildCommonParams(cmd, card, usuarioParaGravar, previsao, motivoPerdido);
                    LogParams(cmd);

                    var result = await cmd.ExecuteScalarAsync();
                    var novoId = Convert.ToInt32(result);

                    _monitor.Log(LogCategory.CRM, LogSeverity.Success,
                        $"Card #{novoId} criado por {usuarioParaGravar}");

                    return novoId;
                }
                else
                {
                    var campoMotivo = motivoPerdido is null ? "" : ", MotivoPerdido = @MotivoPerdido";
                    var sql = $@"
UPDATE CRMC SET
    Descricao = @Descricao,
    CodCliente = @CodCliente,
    NomeCliente = @NomeCliente,
    EmailCliente = @EmailCliente,
    Telefone = @Telefone,
    Celular = @Celular,
    Whats = @Whats,
    Ligacao = @Ligacao,
    Telegram = @Telegram,
    DataHoraUltimaGravacao = GETDATE(),
    DataPrevisaoFechamento = @DataPrevisaoFechamento,
    UsuarioCard = @Usuario,
    Status = @Status,
    TelefoneWhatsApp = @TelefoneWhatsApp,
    ObservacaoCliente = @ObservacaoCliente,
    DataFinalizacao =
        CASE
            WHEN @Status IN ('CONCLUIDO', 'PERDIDO', 'FINALIZADO')
                 AND DataFinalizacao IS NULL
            THEN GETDATE()
            WHEN @Status = 'ABERTO'
            THEN NULL
            ELSE DataFinalizacao
        END,
    Funil = @Funil{campoMotivo}
WHERE Codigo = @Codigo
  AND CodEmp = @Empresa
  AND (ISNULL(@Status, '') <> 'PERDIDO' OR @MotivoPerdido IS NOT NULL OR Status = 'PERDIDO');
SELECT @@ROWCOUNT;";

                    using var cmd = new SqlCommand(sql, conn);
                    BuildCommonParams(cmd, card, usuarioParaGravar, previsao, motivoPerdido);

                    cmd.Parameters.Add(new SqlParameter("@Codigo", SqlDbType.Int)
                    {
                        Value = card.Codigo
                    });

                    LogParams(cmd);

                    if (Convert.ToInt32(await cmd.ExecuteScalarAsync()) == 0)
                        throw new InvalidOperationException(perdido && motivoPerdido is null
                            ? "Informe o motivo de perda antes de finalizar o card como Perdido."
                            : "O card não está disponível na empresa atual.");

                    _monitor.Log(LogCategory.CRM, LogSeverity.Info,
                        $"Card #{card.Codigo} atualizado por {usuarioParaGravar}");

                    return card.Codigo;
                }
            }
            catch (SqlException ex) when (motivoPerdido is not null && ex.Number is 8152 or 2628)
            {
                _monitor.LogException(LogCategory.CRM, ex, $"Tamanho de campo ao salvar o card #{card.Codigo}");
                throw new InvalidOperationException("Um dos campos é maior do que o banco aceita. Revise o tamanho do motivo e dos dados do card.", ex);
            }
            catch (Exception ex)
            {
                _monitor.LogException(LogCategory.CRM, ex,
                    $"SaveCardAsync card #{card.Codigo} usuario {usuarioParaGravar}");
                throw new Exception($"Erro ao salvar card: {ex.Message}", ex);
            }
        }

        private void BuildCommonParams(SqlCommand cmd, CardModels card, string usuario, object previsao, string? motivoPerdido)
        {
            cmd.Parameters.Add(new SqlParameter("@Descricao", SqlDbType.NVarChar, 200) { Value = (object?)card.Descricao ?? DBNull.Value });
            cmd.Parameters.Add(new SqlParameter("@CodCliente", SqlDbType.Int) { Value = (object?)card.CodCliente ?? DBNull.Value });
            cmd.Parameters.Add(new SqlParameter("@NomeCliente", SqlDbType.NVarChar, 200) { Value = (object?)card.NomeCliente ?? DBNull.Value });
            cmd.Parameters.Add(new SqlParameter("@EmailCliente", SqlDbType.NVarChar, 200) { Value = (object?)card.Email ?? DBNull.Value });
            cmd.Parameters.Add(new SqlParameter("@Telefone", SqlDbType.NVarChar, 50) { Value = (object?)card.Telefone ?? DBNull.Value });
            cmd.Parameters.Add(new SqlParameter("@Whats", SqlDbType.Char, 1) { Value = card.WhatsApp ? "S" : "N" });
            cmd.Parameters.Add(new SqlParameter("@Ligacao", SqlDbType.Char, 1) { Value = card.Ligacao ? "S" : "N" });
            cmd.Parameters.Add(new SqlParameter("@Telegram", SqlDbType.Char, 1) { Value = card.Telegram ? "S" : "N" });
            cmd.Parameters.Add(new SqlParameter("@DataPrevisaoFechamento", SqlDbType.Date) { Value = previsao });
            cmd.Parameters.Add(new SqlParameter("@Usuario", SqlDbType.NVarChar, 100) { Value = usuario });
            cmd.Parameters.Add(new SqlParameter("@Status", SqlDbType.NVarChar, 50)
            {
                Value = (object?)card.Status?.Trim().ToUpperInvariant() ?? DBNull.Value
            });
            cmd.Parameters.Add(new SqlParameter("@MotivoPerdido", SqlDbType.NVarChar, -1)
            {
                Value = (object?)motivoPerdido ?? DBNull.Value
            });
            cmd.Parameters.Add(new SqlParameter("@Funil", SqlDbType.NVarChar, 50) { Value = (object?)card.Funil ?? DBNull.Value });
            cmd.Parameters.Add(new SqlParameter("@Empresa", SqlDbType.Int) { Value = card.CodEmp });
            cmd.Parameters.Add(new SqlParameter("@ObservacaoCliente", SqlDbType.NVarChar, -1)
            {
                Value = string.IsNullOrWhiteSpace(card.ObservacaoCliente)
                    ? (object)DBNull.Value
                    : card.ObservacaoCliente.Trim()
            });

            var telefoneNormalizado = !string.IsNullOrWhiteSpace(card.TelefoneWhatsApp)
                ? LimparTelefoneWhatsApp(card.TelefoneWhatsApp)
                : !string.IsNullOrWhiteSpace(card.Celular)
                    ? LimparTelefoneWhatsApp(card.Celular)
                    : null;

            cmd.Parameters.Add(new SqlParameter("@Celular", SqlDbType.NVarChar, 50)
            {
                Value = (object?)telefoneNormalizado ?? DBNull.Value
            });
            cmd.Parameters.Add(new SqlParameter("@TelefoneWhatsApp", SqlDbType.NVarChar, 50)
            {
                Value = (object?)telefoneNormalizado ?? DBNull.Value
            });
        }

        private void LogParams(SqlCommand cmd)
        {
#if DEBUG
            Console.WriteLine("\n=== SQL PARAMS ===");
            foreach (SqlParameter p in cmd.Parameters)
            {
                if (p.ParameterName == "@MotivoPerdido") continue;
                Console.WriteLine($"{p.ParameterName} = {(p.Value == DBNull.Value ? "NULL" : p.Value)}  | Tipo={p.SqlDbType}");
            }
            Console.WriteLine("===================\n");
#endif
        }
        public async Task SalvarAnotacoesAsync(int codCrm, List<AnotacaoModel> anotacoes, string usuario, int codEmp, int codInstancia)
        {
            if (anotacoes == null || anotacoes.Count == 0)
                return;

            using var conn = new SqlConnection(_connection);
            await conn.OpenAsync();

            foreach (var anot in anotacoes.Where(a => a.IsNova))
            {
                try
                {
                    var sql = @"
INSERT INTO CRMAnotacao 
(
    CodCRMC, DataHora, Anotacao, Funil, Usuario,
    LidoCliente, LidoSuporte, Alterado, MensagemExcluida,
    EnvioCliente, StatusWhatsApp,
    Imagem, NomeImagem,
    Audio, AudioMimeType,
    CodEmp, CodInstancia
)
VALUES 
(
    @CodCRMC, @DataHora, @Anotacao, @Funil, @Usuario,
    'N', 'S', 'N', 'N',
    @EnvioCliente, @StatusWhatsApp,
    @Imagem, @NomeImagem,
    @Audio, @AudioMimeType,
    @CodEmp, @CodInstancia
)";

                    using var cmd = new SqlCommand(sql, conn);
                    cmd.Parameters.AddWithValue("@CodCRMC", codCrm);
                    cmd.Parameters.AddWithValue("@DataHora", anot.DataHora);
                    cmd.Parameters.Add("@Anotacao", SqlDbType.NVarChar, -1).Value = anot.Texto ?? ""; // NVarChar: preserva emojis
                    cmd.Parameters.AddWithValue("@Funil", anot.Funil ?? "");
                    cmd.Parameters.AddWithValue("@Usuario", usuario ?? "");
                    cmd.Parameters.AddWithValue("@EnvioCliente", anot.EnvioCliente ?? "N");
                    cmd.Parameters.AddWithValue("@CodEmp", codEmp);
                    cmd.Parameters.Add("@CodInstancia", SqlDbType.Int).Value =
    codInstancia > 0 ? codInstancia : (object)DBNull.Value;
                    cmd.Parameters.Add(new SqlParameter("@StatusWhatsApp", SqlDbType.VarChar)
                    {
                        Value = string.IsNullOrWhiteSpace(anot.StatusWhatsApp)
            ? (object)DBNull.Value
            : anot.StatusWhatsApp
                    });

                    // NomeImagem — apenas uma vez
                    cmd.Parameters.AddWithValue("@NomeImagem",
                        string.IsNullOrWhiteSpace(anot.NomeImagem) ? (object)DBNull.Value : anot.NomeImagem);

                    // Imagem — bytes
                    object imagemBytes = DBNull.Value;
                    if (anot.ImagemBytes != null && anot.ImagemBytes.Length > 0)
                    {
                        imagemBytes = anot.ImagemBytes;
                    }
                    else if (!string.IsNullOrWhiteSpace(anot.CaminhoImagem) && anot.CaminhoImagem.Contains(";base64,"))
                    {
                        var base64 = anot.CaminhoImagem.Split(",")[1];
                        imagemBytes = Convert.FromBase64String(base64);
                    }
                    cmd.Parameters.Add(new SqlParameter("@Imagem", SqlDbType.VarBinary) { Value = imagemBytes });

                    // Áudio — bytes
                    object audioBytes = DBNull.Value;
                    if (!string.IsNullOrWhiteSpace(anot.Audio))
                    {
                        var base64 = anot.Audio.Contains(",")
                            ? anot.Audio.Split(',')[1]
                            : anot.Audio;
                        audioBytes = Convert.FromBase64String(base64);
                    }
                    cmd.Parameters.Add(new SqlParameter("@Audio", SqlDbType.VarBinary) { Value = audioBytes });
                    cmd.Parameters.AddWithValue("@AudioMimeType",
                        string.IsNullOrWhiteSpace(anot.AudioMimeType) ? (object)DBNull.Value : anot.AudioMimeType);

                    await cmd.ExecuteNonQueryAsync();
                    anot.IsNova = false;
                }
                catch (Exception ex)
                {
                    _monitor.LogException(LogCategory.CRM, ex,
                        $"SalvarAnotacoesAsync codCrm={codCrm}");
                    throw;
                }
            }
        }

        private string LimparTelefoneWhatsApp(string telefone)
        {
            if (string.IsNullOrWhiteSpace(telefone))
                return "";

            // Mesmo formato que o webhook grava (TelefoneBR): DDD 11–30 com o 9, DDD 31+ sem o 9.
            // Antes só colocava o 55, e o card manual ficava num formato diferente do WhatsApp.
            return TelefoneBR.Normalizar(telefone);
        }

        /// <summary>Grava a agenda. Devolve false quando já existe uma igual pendente (e não grava de novo).</summary>
        public async Task<bool> SalvarAgendaAsync(AgendaModel agenda)
        {
            using var conn = new SqlConnection(_connection);
            await conn.OpenAsync();
            await GarantirColunasAgendaAsync(conn);
            return await SalvarAgendaAsync(agenda, conn, null);
        }

        internal static async Task<bool> SalvarAgendaAsync(AgendaModel agenda, SqlConnection conn, SqlTransaction? tx)
        {
            // ✅ Verificar se já existe agenda neste dia (EVITAR DUPLICATAS)
            var sqlVerifica = @"
SELECT COUNT(*) FROM Agenda
WHERE CodEmp = @Empresa
  AND CAST(DataAgendamento AS DATE) = CAST(@Data AS DATE)
  AND Descricao = @Descricao
  AND Usuario = @Usuario
  AND HoraAgendamento = @Hora
  AND ISNULL(Status, '') <> 'RESOLVIDO'";

            using var cmdVerifica = new SqlCommand(sqlVerifica, conn, tx);
            cmdVerifica.Parameters.AddWithValue("@Empresa", agenda.CodEmp);
            cmdVerifica.Parameters.AddWithValue("@Data", agenda.DataAgendamento);
            cmdVerifica.Parameters.AddWithValue("@Descricao", agenda.Descricao ?? "");
            cmdVerifica.Parameters.AddWithValue("@Usuario", agenda.Usuario);
            cmdVerifica.Parameters.AddWithValue("@Hora", agenda.HoraAgendamento);

            var count = (int)await cmdVerifica.ExecuteScalarAsync();
            if (count > 0)
            {
                // ✅ Já existe, não salva duplicada (quem chamou avisa o usuário)
                return false;
            }

            var sql = @"
INSERT INTO Agenda
(
    Descricao,
    DataAgendamento,
    HoraAgendamento,
    CodCliente,
    NomeCliente,
    EmailCliente,
    DataHoraUltimaGravacao,
    UsuarioUltimaGravacao,
    Status,
    CodEmp,
    CodCRMC,
    Usuario,
    TipoRepeticao,
    FrequenciaRepeticao,
    DataFimRepeticao,
    DiasRepeticao,
    Origem,
    GrupoAgenda
)
VALUES
(
    @Descricao,
    @Data,
    @Hora,
    @CodCliente,
    @NomeCliente,
    @EmailCliente,
    GETDATE(),
    @UsuarioUltimaGravacao,
    @Status,
    @Empresa,
    @CodCRMC,
    @Usuario,
    @TipoRepeticao,
    @FrequenciaRepeticao,
    @DataFimRepeticao,
    @DiasRepeticao,
    @Origem,
    @GrupoAgenda
)";

            using var cmd = new SqlCommand(sql, conn, tx);

            // TEXTOS
            cmd.Parameters.Add("@Descricao", SqlDbType.NVarChar, 200)
                .Value = agenda.Descricao ?? "";

            cmd.Parameters.Add("@NomeCliente", SqlDbType.NVarChar, 200)
                .Value = agenda.NomeCliente ?? "";

            cmd.Parameters.Add("@EmailCliente", SqlDbType.NVarChar, 200)
                .Value = agenda.EmailCliente ?? "";

            // DATAS / HORA
            cmd.Parameters.Add("@Data", SqlDbType.Date)
                .Value = agenda.DataAgendamento;

            cmd.Parameters.Add("@Hora", SqlDbType.Time)
                .Value = agenda.HoraAgendamento;

            // USUÁRIOS
            cmd.Parameters.Add("@UsuarioUltimaGravacao", SqlDbType.NVarChar, 100)
                .Value = agenda.Usuario;

            cmd.Parameters.Add("@Usuario", SqlDbType.NVarChar, 100)
                .Value = agenda.Usuario;

            // STATUS
            cmd.Parameters.Add("@Status", SqlDbType.NVarChar, 20)
                .Value = agenda.Status;

            // EMPRESA
            cmd.Parameters.Add("@Empresa", SqlDbType.Int)
                .Value = agenda.CodEmp;

            // 🔹 CLIENTE (NUNCA NULL)
            cmd.Parameters.Add("@CodCliente", SqlDbType.Int)
                .Value = agenda.CodCliente > 0 ? agenda.CodCliente : 0;

            // 🔹 CRM (NUNCA NULL)
            cmd.Parameters.Add("@CodCRMC", SqlDbType.Int)
                .Value = agenda.CodCRMC.HasValue && agenda.CodCRMC > 0
                    ? agenda.CodCRMC.Value
                    : 0;

            // ===== CAMPOS DE REPETIÇÃO =====
            cmd.Parameters.Add("@TipoRepeticao", SqlDbType.NVarChar, 20)
                .Value = (object?)agenda.TipoRepeticao ?? DBNull.Value;

            cmd.Parameters.Add("@FrequenciaRepeticao", SqlDbType.NVarChar, 20)
                .Value = (object?)agenda.FrequenciaRepeticao ?? DBNull.Value;

            cmd.Parameters.Add("@DataFimRepeticao", SqlDbType.Date)
                .Value = (object?)agenda.DataFimRepeticao ?? DBNull.Value;

            cmd.Parameters.Add("@DiasRepeticao", SqlDbType.NVarChar, 50)
                .Value = (object?)agenda.DiasRepeticao ?? DBNull.Value;

            cmd.Parameters.Add("@Origem", SqlDbType.NVarChar, 50)
                .Value = (object?)agenda.Origem ?? DBNull.Value;

            cmd.Parameters.Add("@GrupoAgenda", SqlDbType.UniqueIdentifier)
                .Value = agenda.GrupoAgenda.HasValue ? agenda.GrupoAgenda.Value : DBNull.Value;

            await cmd.ExecuteNonQueryAsync();
            return true;
        }

        public async Task<List<AgendaModel>> GetAgendasAsync(int codCrmc)
        {
            var list = new List<AgendaModel>();

            using var conn = new SqlConnection(_connection);
            await conn.OpenAsync();

            var sql = @"
        SELECT Codigo, Descricao, DataAgendamento, HoraAgendamento, Status
        FROM Agenda
        WHERE CodCRMC = @CodCRMC
        ORDER BY DataAgendamento, HoraAgendamento";

            using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@CodCRMC", codCrmc);

            using var rd = await cmd.ExecuteReaderAsync();
            while (await rd.ReadAsync())
            {
                list.Add(new AgendaModel
                {
                    Codigo = rd.GetInt32(0),
                    Descricao = rd.GetString(1),
                    DataAgendamento = rd.GetDateTime(2),
                    HoraAgendamento = TimeSpan.Parse(rd["HoraAgendamento"].ToString()!),
                    Status = rd["Status"]?.ToString() ?? "AGENDADO"
                });
            }

            return list;
        }

        public async Task ResolverAgendaAsync(int codigo, string? usuario = null)
        {
            using var conn = new SqlConnection(_connection);
            await conn.OpenAsync();
            await GarantirColunasAgendaAsync(conn);

            using var cmd = new SqlCommand(@"
UPDATE Agenda
SET Status = 'RESOLVIDO',
    ResolvidoPor = @Por,
    ResolvidoEm = GETDATE(),
    DataHoraUltimaGravacao = GETDATE()
WHERE Codigo = @Codigo", conn);
            cmd.Parameters.AddWithValue("@Codigo", codigo);
            cmd.Parameters.Add("@Por", SqlDbType.NVarChar, 100).Value =
                string.IsNullOrWhiteSpace(usuario) ? DBNull.Value : usuario.Trim().ToUpperInvariant();

            await cmd.ExecuteNonQueryAsync();
            _monitor.Log(LogCategory.CRM, LogSeverity.Info,
                $"Agenda #{codigo} resolvida");
        }

        /// <summary>Volta a agenda para pendente (desfazer o finalizar).</summary>
        public async Task ReabrirAgendaAsync(int codigo)
        {
            using var conn = new SqlConnection(_connection);
            await conn.OpenAsync();
            await GarantirColunasAgendaAsync(conn);

            using var cmd = new SqlCommand(@"
UPDATE Agenda
SET Status = 'AGENDADO', ResolvidoPor = NULL, ResolvidoEm = NULL, DataHoraUltimaGravacao = GETDATE()
WHERE Codigo = @Codigo", conn);
            cmd.Parameters.AddWithValue("@Codigo", codigo);
            await cmd.ExecuteNonQueryAsync();
        }

        /// <summary>Exclui a agenda. Se for uma agenda repetitiva, exclui a repetição inteira (com os dias gravados).</summary>
        public async Task ExcluirAgendaAsync(int codigo, int codEmp)
        {
            using var conn = new SqlConnection(_connection);
            await conn.OpenAsync();
            using var cmd = new SqlCommand(@"
DELETE FROM Agenda
WHERE CodEmp = @Empresa AND (Codigo = @Codigo OR AgendaPaiCodigo = @Codigo);", conn);
            cmd.Parameters.Add("@Codigo", SqlDbType.Int).Value = codigo;
            cmd.Parameters.Add("@Empresa", SqlDbType.Int).Value = codEmp;
            await cmd.ExecuteNonQueryAsync();
            _monitor.Log(LogCategory.CRM, LogSeverity.Info, $"Agenda #{codigo} excluída");
        }

        /// <summary>
        /// Exclui só um dia de uma agenda repetitiva. O dia fica gravado como EXCLUIDO para a repetição
        /// não voltar a mostrar ele.
        /// </summary>
        public async Task ExcluirDiaRepeticaoAsync(int codigoDia, int codEmp)
        {
            using var conn = new SqlConnection(_connection);
            await conn.OpenAsync();
            using var cmd = new SqlCommand(@"
UPDATE Agenda SET Status = 'EXCLUIDO', DataHoraUltimaGravacao = GETDATE()
WHERE Codigo = @Codigo AND CodEmp = @Empresa AND AgendaPaiCodigo IS NOT NULL;", conn);
            cmd.Parameters.Add("@Codigo", SqlDbType.Int).Value = codigoDia;
            cmd.Parameters.Add("@Empresa", SqlDbType.Int).Value = codEmp;
            await cmd.ExecuteNonQueryAsync();
        }

        /// <summary>Exclui a agenda de todos que receberam (criada para vários usuários de uma vez).</summary>
        public async Task ExcluirGrupoAgendaAsync(Guid grupo, int codEmp)
        {
            using var conn = new SqlConnection(_connection);
            await conn.OpenAsync();
            await GarantirColunasAgendaAsync(conn);
            using var cmd = new SqlCommand(@"
DELETE FROM Agenda
WHERE CodEmp = @Empresa
  AND AgendaPaiCodigo IN (SELECT Codigo FROM Agenda WHERE GrupoAgenda = @Grupo AND CodEmp = @Empresa);

DELETE FROM Agenda WHERE GrupoAgenda = @Grupo AND CodEmp = @Empresa;", conn);
            cmd.Parameters.Add("@Grupo", SqlDbType.UniqueIdentifier).Value = grupo;
            cmd.Parameters.Add("@Empresa", SqlDbType.Int).Value = codEmp;
            await cmd.ExecuteNonQueryAsync();
            _monitor.Log(LogCategory.CRM, LogSeverity.Info, $"Agenda do grupo {grupo} excluída de todos");
        }

        public async Task AtualizarAgendaAsync(AgendaModel agenda)
        {
            using var conn = new SqlConnection(_connection);
            await conn.OpenAsync();

            var sql = @"
    UPDATE Agenda
    SET Descricao = @Descricao,
    DataAgendamento = @Data,
    HoraAgendamento = @Hora,
    CodCliente = @CodCliente,
    NomeCliente = @NomeCliente,
    EmailCliente = @EmailCliente,
    DataHoraUltimaGravacao = GETDATE(),
    UsuarioUltimaGravacao = @Usuario,
    Usuario = @Usuario,
    Status = @Status,
    CodEmp = @Empresa,
    CodCRMC = @CodCRMC,
    TipoRepeticao = @TipoRepeticao,
    FrequenciaRepeticao = @FrequenciaRepeticao,
    DataFimRepeticao = @DataFimRepeticao,
    DiasRepeticao = @DiasRepeticao,
    Origem = @Origem
WHERE Codigo = @Codigo;";

            using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@Codigo", agenda.Codigo);
            cmd.Parameters.AddWithValue("@Descricao", agenda.Descricao);
            cmd.Parameters.AddWithValue("@Data", agenda.DataAgendamento);
            cmd.Parameters.AddWithValue("@Hora", agenda.HoraAgendamento);
            cmd.Parameters.AddWithValue("@CodCliente", agenda.CodCliente);
            cmd.Parameters.AddWithValue("@NomeCliente", agenda.NomeCliente ?? "");
            cmd.Parameters.AddWithValue("@EmailCliente", agenda.EmailCliente ?? "");
            cmd.Parameters.AddWithValue("@Usuario", agenda.Usuario);
            cmd.Parameters.AddWithValue("@Status", agenda.Status);
            cmd.Parameters.AddWithValue("@Empresa", agenda.CodEmp);
            cmd.Parameters.AddWithValue("@CodCRMC", agenda.CodCRMC ?? (object)DBNull.Value);

            // Campos de repetição
            cmd.Parameters.AddWithValue("@TipoRepeticao", (object?)agenda.TipoRepeticao ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@FrequenciaRepeticao", (object?)agenda.FrequenciaRepeticao ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@DataFimRepeticao", (object?)agenda.DataFimRepeticao ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@DiasRepeticao", (object?)agenda.DiasRepeticao ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Origem", (object?)agenda.Origem ?? DBNull.Value);

            await cmd.ExecuteNonQueryAsync();
        }

        private const string SqlSelectAgenda = @"
SELECT 
    a.Codigo,
    a.Descricao,
    a.DataAgendamento,
    a.HoraAgendamento,
    a.CodCliente,
    a.NomeCliente,
    ISNULL(c.Apelido, '') AS ApelidoCliente,
    a.EmailCliente,
    a.UsuarioUltimaGravacao AS Usuario,
    a.Status,
    a.CodEmp,
    a.CodCRMC,
    a.TipoRepeticao,
    a.FrequenciaRepeticao,
    a.DataFimRepeticao,
    a.DiasRepeticao,
    a.Origem,
    a.AgendaPaiCodigo,
    ISNULL(c.Celular,'') AS NumeroTelefone,
    a.GrupoAgenda,
    a.ResolvidoPor,
    a.ResolvidoEm
FROM Agenda a
LEFT JOIN Cliente c ON c.Codigo = a.CodCliente";

        // Colunas novas da Agenda (criadas na primeira vez)
        private static volatile bool _colunasAgendaOk;

        private static async Task GarantirColunasAgendaAsync(SqlConnection conn)
        {
            if (_colunasAgendaOk) return;
            using var cmd = new SqlCommand(@"
IF COL_LENGTH('dbo.Agenda', 'GrupoAgenda') IS NULL
    ALTER TABLE dbo.Agenda ADD GrupoAgenda UNIQUEIDENTIFIER NULL;
IF COL_LENGTH('dbo.Agenda', 'ResolvidoPor') IS NULL
    ALTER TABLE dbo.Agenda ADD ResolvidoPor NVARCHAR(100) NULL;
IF COL_LENGTH('dbo.Agenda', 'ResolvidoEm') IS NULL
    ALTER TABLE dbo.Agenda ADD ResolvidoEm DATETIME NULL;", conn);
            await cmd.ExecuteNonQueryAsync();
            _colunasAgendaOk = true;
        }

        private const string SqlOrdemAgenda = @"
ORDER BY 
    CASE WHEN a.Status = 'AGENDADO' THEN 0 ELSE 1 END,
    a.DataAgendamento,
    a.HoraAgendamento";

        private static AgendaModel LerAgenda(SqlDataReader rd) => new()
        {
            Codigo = rd.GetInt32(0),
            Descricao = rd.GetString(1),
            DataAgendamento = rd.GetDateTime(2),
            HoraAgendamento = TimeSpan.Parse(rd["HoraAgendamento"].ToString()!),
            CodCliente = rd.IsDBNull(4) ? 0 : rd.GetInt32(4),
            NomeCliente = rd["NomeCliente"]?.ToString() ?? "",
            ApelidoCliente = rd["ApelidoCliente"]?.ToString() ?? "",
            EmailCliente = rd["EmailCliente"]?.ToString() ?? "",
            Usuario = rd["Usuario"]?.ToString() ?? "",
            Status = rd["Status"]?.ToString() ?? "AGENDADO",
            CodEmp = Convert.ToInt32(rd["CodEmp"]),
            CodCRMC = rd["CodCRMC"] == DBNull.Value ? 0 : Convert.ToInt32(rd["CodCRMC"]),
            TipoRepeticao = rd["TipoRepeticao"] == DBNull.Value ? null : rd["TipoRepeticao"]?.ToString(),
            FrequenciaRepeticao = rd["FrequenciaRepeticao"] == DBNull.Value ? null : rd["FrequenciaRepeticao"]?.ToString(),
            DataFimRepeticao = rd["DataFimRepeticao"] == DBNull.Value ? null : Convert.ToDateTime(rd["DataFimRepeticao"]),
            DiasRepeticao = rd["DiasRepeticao"] == DBNull.Value ? null : rd["DiasRepeticao"]?.ToString(),
            Origem = rd["Origem"] == DBNull.Value ? null : rd["Origem"]?.ToString(),
            AgendaPaiCodigo = rd["AgendaPaiCodigo"] == DBNull.Value ? null : Convert.ToInt32(rd["AgendaPaiCodigo"]),
            NumeroTelefone = rd["NumeroTelefone"]?.ToString() ?? "",
            GrupoAgenda = rd["GrupoAgenda"] == DBNull.Value ? null : (Guid)rd["GrupoAgenda"],
            ResolvidoPor = rd["ResolvidoPor"] == DBNull.Value ? null : rd["ResolvidoPor"].ToString(),
            ResolvidoEm = rd["ResolvidoEm"] == DBNull.Value ? null : Convert.ToDateTime(rd["ResolvidoEm"])
        };

        /// <summary>Todas as agendas da empresa, desde sempre. Para telas use <see cref="GetAgendasPeriodoAsync"/>.</summary>
        public async Task<List<AgendaModel>> GetAgendasEmpresaAsync(int empresa)
        {
            var list = new List<AgendaModel>();

            using var conn = new SqlConnection(_connection);
            await conn.OpenAsync();
            await GarantirColunasAgendaAsync(conn);

            using var cmd = new SqlCommand(SqlSelectAgenda + @"
WHERE a.CodEmp = @Empresa" + SqlOrdemAgenda, conn);
            cmd.Parameters.AddWithValue("@Empresa", empresa);

            using var rd = await cmd.ExecuteReaderAsync();
            while (await rd.ReadAsync())
                list.Add(LerAgenda(rd));

            return list;
        }

        /// <summary>
        /// Agendas de um período (<paramref name="de"/> a <paramref name="ate"/>, inclusive) mais as regras das
        /// agendas repetitivas em andamento (o mestre, para montar os dias). Com <paramref name="usuario"/>, só as dele.
        /// </summary>
        public async Task<List<AgendaModel>> GetAgendasPeriodoAsync(int empresa, DateTime de, DateTime ate, string? usuario = null)
        {
            var list = new List<AgendaModel>();
            if (ate < de) ate = de;

            using var conn = new SqlConnection(_connection);
            await conn.OpenAsync();
            await GarantirColunasAgendaAsync(conn);

            using var cmd = new SqlCommand(SqlSelectAgenda + @"
WHERE a.CodEmp = @Empresa
  AND (@Usuario IS NULL OR UPPER(a.UsuarioUltimaGravacao) = @Usuario)
  AND (
        (a.DataAgendamento >= @De AND a.DataAgendamento < @AteMais1)
     OR (a.AgendaPaiCodigo IS NULL
         AND ISNULL(a.TipoRepeticao, '') NOT IN ('', 'UmaVez')
         AND ISNULL(a.Status, '') <> 'RESOLVIDO')
  )" + SqlOrdemAgenda, conn);
            cmd.Parameters.Add("@Empresa", SqlDbType.Int).Value = empresa;
            cmd.Parameters.Add("@De", SqlDbType.Date).Value = de.Date;
            cmd.Parameters.Add("@AteMais1", SqlDbType.Date).Value = ate.Date.AddDays(1);
            cmd.Parameters.Add("@Usuario", SqlDbType.NVarChar, 100).Value =
                string.IsNullOrWhiteSpace(usuario) ? (object)DBNull.Value : usuario.Trim().ToUpperInvariant();

            using var rd = await cmd.ExecuteReaderAsync();
            while (await rd.ReadAsync())
                list.Add(LerAgenda(rd));

            return list;
        }

        /// <summary>
        /// Grava o dia <paramref name="dataOcorrencia"/> de uma agenda repetitiva e devolve o código.
        /// Se o dia já estiver gravado, devolve o que existe (não grava duas vezes, nem com duas pessoas ao mesmo tempo).
        /// </summary>
        public async Task<int> MaterializarOcorrenciaAgendaAsync(AgendaModel agendaMestre, DateTime dataOcorrencia)
        {
            using var conn = new SqlConnection(_connection);
            await conn.OpenAsync();

            var sql = @"
SET NOCOUNT ON;
SET XACT_ABORT ON;
DECLARE @Cod INT;

BEGIN TRAN;

SELECT TOP 1 @Cod = Codigo
FROM Agenda WITH (UPDLOCK, HOLDLOCK)
WHERE AgendaPaiCodigo = @AgendaPaiCodigo
  AND CodEmp = @Empresa
  AND CAST(DataAgendamento AS DATE) = @Data
ORDER BY CASE WHEN Status = 'RESOLVIDO' THEN 0 ELSE 1 END, Codigo;

IF @Cod IS NULL
BEGIN
    INSERT INTO Agenda
    (
        Descricao, DataAgendamento, HoraAgendamento, CodCliente, NomeCliente, EmailCliente,
        DataHoraUltimaGravacao, UsuarioUltimaGravacao, Status, CodEmp, CodCRMC, Usuario, Origem, AgendaPaiCodigo
    )
    VALUES
    (
        @Descricao, @Data, @Hora, @CodCliente, @NomeCliente, @EmailCliente,
        GETDATE(), @Usuario, @Status, @Empresa, @CodCRMC, @Usuario, @Origem, @AgendaPaiCodigo
    );
    SET @Cod = CAST(SCOPE_IDENTITY() AS INT);
END

COMMIT;

SELECT @Cod;";

            using var cmd = new SqlCommand(sql, conn);

            cmd.Parameters.Add("@Descricao", SqlDbType.NVarChar, 200).Value = agendaMestre.Descricao ?? "";
            cmd.Parameters.Add("@Data", SqlDbType.Date).Value = dataOcorrencia.Date;
            cmd.Parameters.Add("@Hora", SqlDbType.Time).Value = agendaMestre.HoraAgendamento;
            cmd.Parameters.Add("@CodCliente", SqlDbType.Int).Value = agendaMestre.CodCliente > 0 ? agendaMestre.CodCliente : 0;
            cmd.Parameters.Add("@NomeCliente", SqlDbType.NVarChar, 200).Value = agendaMestre.NomeCliente ?? "";
            cmd.Parameters.Add("@EmailCliente", SqlDbType.NVarChar, 200).Value = agendaMestre.EmailCliente ?? "";
            cmd.Parameters.Add("@Usuario", SqlDbType.NVarChar, 100).Value = agendaMestre.Usuario;
            cmd.Parameters.Add("@Status", SqlDbType.NVarChar, 20).Value = "AGENDADO";
            cmd.Parameters.Add("@Empresa", SqlDbType.Int).Value = agendaMestre.CodEmp;
            cmd.Parameters.Add("@CodCRMC", SqlDbType.Int).Value = agendaMestre.CodCRMC.HasValue && agendaMestre.CodCRMC > 0 ? agendaMestre.CodCRMC.Value : 0;
            cmd.Parameters.Add("@Origem", SqlDbType.NVarChar, 50).Value = (object?)agendaMestre.Origem ?? DBNull.Value;
            cmd.Parameters.Add("@AgendaPaiCodigo", SqlDbType.Int).Value = agendaMestre.Codigo;

            var codigo = await cmd.ExecuteScalarAsync();
            return Convert.ToInt32(codigo);
        }

        /// <summary>
        /// Encerra uma agenda repetitiva: <paramref name="ultimoDia"/> é o último dia que ainda acontece.
        /// Os dias seguintes que já estavam gravados e não foram resolvidos são apagados.
        /// </summary>
        public async Task EncerrarRepeticaoAgendaAsync(int codMestre, int codEmp, DateTime ultimoDia)
        {
            using var conn = new SqlConnection(_connection);
            await conn.OpenAsync();

            using var cmd = new SqlCommand(@"
UPDATE Agenda
SET TipoRepeticao = 'PorTempo',
    DataFimRepeticao = @Dia,
    DataHoraUltimaGravacao = GETDATE()
WHERE Codigo = @Mestre AND CodEmp = @Empresa;

DELETE FROM Agenda
WHERE AgendaPaiCodigo = @Mestre
  AND CodEmp = @Empresa
  AND CAST(DataAgendamento AS DATE) > @Dia
  AND ISNULL(Status, '') <> 'RESOLVIDO';", conn);
            cmd.Parameters.Add("@Mestre", SqlDbType.Int).Value = codMestre;
            cmd.Parameters.Add("@Empresa", SqlDbType.Int).Value = codEmp;
            cmd.Parameters.Add("@Dia", SqlDbType.Date).Value = ultimoDia.Date;
            await cmd.ExecuteNonQueryAsync();

            _monitor.Log(LogCategory.CRM, LogSeverity.Info,
                $"Repetição da agenda #{codMestre} encerrada em {ultimoDia:dd/MM/yyyy}");
        }

        public async Task<List<AgendaModel>> GetAgendasFiltradasAsync(
    int empresa,
    string status,
    DateTime? inicio,
    DateTime? fim)
        {
            var list = new List<AgendaModel>();

            using var conn = new SqlConnection(_connection);
            await conn.OpenAsync();

            var sql = @"
SELECT TOP 30
    Codigo, Descricao, DataAgendamento, HoraAgendamento,
    UsuarioUltimaGravacao, Status, CodCRMC
FROM Agenda
WHERE CodEmp = @Empresa
  AND (@Status = 'TODOS' OR Status = @Status)
  AND (@Inicio IS NULL OR DataAgendamento >= @Inicio)
  AND (@Fim IS NULL OR DataAgendamento <= @Fim)
ORDER BY DataAgendamento DESC, HoraAgendamento DESC";

            using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@Empresa", empresa);
            cmd.Parameters.AddWithValue("@Status", status);
            cmd.Parameters.AddWithValue("@Inicio", (object?)inicio ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Fim", (object?)fim ?? DBNull.Value);

            using var rd = await cmd.ExecuteReaderAsync();
            while (await rd.ReadAsync())
            {
                list.Add(new AgendaModel
                {
                    Codigo = rd.GetInt32(0),
                    Descricao = rd.GetString(1),
                    DataAgendamento = rd.GetDateTime(2),
                    HoraAgendamento = TimeSpan.Parse(rd["HoraAgendamento"].ToString()!),
                    Usuario = rd["UsuarioUltimaGravacao"].ToString()!,
                    Status = rd["Status"].ToString()!,
                    CodCRMC = rd.GetInt32(6)
                });
            }

            return list;
        }

        public async Task<List<AnotacaoModel>> GetAnotacoesAsync(int codCrm)
        {
            var list = new List<AnotacaoModel>();
            using var conn = new SqlConnection(_connection);
            await conn.OpenAsync();

            // Não traz os bytes de imagem/áudio: a tela carrega cada arquivo pelo link assinado
            // (/api/cards/anexo e /api/cards/audio), igual aos tickets. Antes vinha tudo em base64
            // a cada abertura e a cada atualização de 5s do card.
            var sql = @"SELECT Codigo, DataHora, Anotacao, Funil, EnvioCliente, StatusWhatsApp, CaminhoImagem, NomeImagem,
       CASE WHEN Imagem IS NOT NULL THEN 1 ELSE 0 END AS TemImagem,
       CASE WHEN Audio IS NOT NULL THEN 1 ELSE 0 END AS TemAudio,
       AudioMimeType, Alterado, MensagemExcluida, Usuario,
       TranscricaoAudio, AudioTranscrito,
       ISNULL(ReacaoCliente, '') AS ReacaoCliente
FROM CRMAnotacao
WHERE CodCRMC = @CodCRMC
ORDER BY Codigo DESC";

            using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@CodCRMC", codCrm);

            using var rd = await cmd.ExecuteReaderAsync();
            while (await rd.ReadAsync())
            {
                var codigo = rd.GetInt32(rd.GetOrdinal("Codigo"));
                var temImagem = Convert.ToInt32(rd["TemImagem"]) == 1;
                var temAudio = Convert.ToInt32(rd["TemAudio"]) == 1;
                var nomeImagem = rd["NomeImagem"]?.ToString() ?? "";
                if (temImagem && string.IsNullOrWhiteSpace(nomeImagem))
                    nomeImagem = "imagem.jpg";

                list.Add(new AnotacaoModel
                {
                    Codigo = codigo,
                    DataHora = rd.GetDateTime(rd.GetOrdinal("DataHora")),
                    Texto = rd["Anotacao"]?.ToString() ?? "",
                    Funil = rd["Funil"]?.ToString() ?? "",
                    EnvioCliente = rd["EnvioCliente"]?.ToString() ?? "",
                    StatusWhatsApp = rd["StatusWhatsApp"]?.ToString() ?? "",
                    NomeImagem = nomeImagem,
                    Audio = temAudio ? AssinaturaHelp.LinkCardAudio(codigo) : "",
                    AudioMimeType = rd["AudioMimeType"]?.ToString() ?? "",
                    Alterado = rd["Alterado"]?.ToString() ?? "N",
                    MensagemExcluida = rd["MensagemExcluida"]?.ToString() ?? "N",
                    Usuario = rd["Usuario"]?.ToString() ?? "",
                    TranscricaoAudio = rd["TranscricaoAudio"] == DBNull.Value ? "" : rd["TranscricaoAudio"]?.ToString() ?? "",
                    AudioTranscrito = rd["AudioTranscrito"] == DBNull.Value ? "N" : rd["AudioTranscrito"]?.ToString() ?? "N",
                    ReacaoCliente = rd["ReacaoCliente"]?.ToString() ?? "",
                    TemImagem = temImagem,
                    ImagemBytes = null,
                    CaminhoImagem = temImagem
                        ? AssinaturaHelp.LinkCardAnexo(codigo)
                        : rd["CaminhoImagem"]?.ToString() ?? "",
                });
            }

            return list;
        }

        /// <summary>
        /// "Impressão digital" leve das mensagens do card (sem ler texto longo nem mídia).
        /// O card aberto consulta isto a cada 5s e só recarrega a conversa quando muda.
        /// </summary>
        public async Task<string> ObterAssinaturaAnotacoesAsync(int codCrm)
        {
            using var conn = new SqlConnection(_connection);
            await conn.OpenAsync();

            const string sql = @"
SELECT COUNT(*),
       ISNULL(MAX(Codigo), 0),
       ISNULL(CHECKSUM_AGG(CHECKSUM(Codigo, StatusWhatsApp, Alterado, MensagemExcluida, AudioTranscrito,
                                    DATALENGTH(Anotacao), DATALENGTH(TranscricaoAudio), ReacaoCliente)), 0)
FROM CRMAnotacao
WHERE CodCRMC = @CodCRMC";

            using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@CodCRMC", codCrm);
            using var rd = await cmd.ExecuteReaderAsync();
            if (!await rd.ReadAsync()) return "0";
            return $"{rd.GetInt32(0)}:{rd.GetInt32(1)}:{rd.GetInt32(2)}";
        }

        /// <summary>Carrega os bytes do anexo só quando alguém precisa deles (ex.: mandar o print para a IA).</summary>
        public async Task<byte[]?> CarregarImagemAnotacaoAsync(AnotacaoModel? anot)
        {
            if (anot == null) return null;
            if (anot.ImagemBytes != null && anot.ImagemBytes.Length > 0) return anot.ImagemBytes;
            if (!anot.TemImagem || anot.Codigo <= 0) return null;

            using var conn = new SqlConnection(_connection);
            await conn.OpenAsync();
            using var cmd = new SqlCommand("SELECT Imagem, ArquivoImagem FROM CRMAnotacao WHERE Codigo = @Codigo AND Imagem IS NOT NULL", conn);
            cmd.Parameters.AddWithValue("@Codigo", anot.Codigo);
            using var rd = await cmd.ExecuteReaderAsync();
            if (!await rd.ReadAsync()) return null;
            var b = await MidiaArquivo.ResolverAsync(rd[0], rd[1] as string);
            anot.ImagemBytes = b is { Length: > 0 } ? b : null;
            return anot.ImagemBytes;
        }

        public async Task<List<CardModels>> BuscarCardsAsync(string nome, string telefone, int empresa)
        {
            var lista = new List<CardModels>();

            using var conn = new SqlConnection(_connection);
            await conn.OpenAsync();

            // 🔹 Normaliza telefone digitado
            telefone = new string((telefone ?? "").Where(char.IsDigit).ToArray());

            var sql = @"
        SELECT Codigo, Descricao, Celular
FROM CRMC
WHERE CodEmp = @Empresa
AND (
       (@Nome <> '' AND Descricao LIKE '%' + @Nome + '%')
    OR (@Tel  <> '' AND 
        REPLACE(REPLACE(REPLACE(REPLACE(Celular, '-', ''), ' ', ''), '(', ''), ')', '')
        LIKE '%' + @Tel + '%')
)
ORDER BY Descricao

    ";

            using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@Empresa", empresa);
            cmd.Parameters.AddWithValue("@Nome", nome ?? "");
            cmd.Parameters.AddWithValue("@Tel", telefone ?? "");

            using var rdr = await cmd.ExecuteReaderAsync();
            while (await rdr.ReadAsync())
            {
                lista.Add(new CardModels
                {
                    Codigo = rdr.GetInt32(0),
                    Descricao = rdr.GetString(1),
                    Celular = rdr.IsDBNull(2) ? "" : rdr.GetString(2)
                });
            }

            return lista;
        }
        public async Task<List<ClienteModel>> BuscarClientesAsync(string termo, int empresa)
        {
            var resultado = new List<ClienteModel>();

            using var conn = new SqlConnection(_connection);
            await conn.OpenAsync();

            var sql = @"
SELECT TOP 10 
    Codigo,
    Nome,
    Apelido,
    Telefone
FROM Cliente
WHERE 
    (
        Nome     LIKE @Termo
     OR Apelido  LIKE @Termo
     OR Telefone LIKE @Termo
    )
ORDER BY Nome";

            using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@Empresa", empresa);
            cmd.Parameters.AddWithValue("@Termo", "%" + termo + "%");

            using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                resultado.Add(new ClienteModel
                {
                    Codigo = reader.GetInt32(0),
                    Nome = reader.GetString(1),
                    Apelido = reader.IsDBNull(2) ? "" : reader.GetString(2)
                });
            }


            return resultado;
        }

        public async Task<List<UserItem>> GetUsuariosAsync(int empresa)
        {
            var list = new List<UserItem>();
            using var conn = new SqlConnection(_connection);
            await conn.OpenAsync();

            // ✅ Busca todos os usuários cadastrados
            var sql = @"SELECT DISTINCT Usuario FROM Usuario
            WHERE CodEmp = @Empresa
              AND ISNULL(Inativo,'N') = 'N'
              AND ISNULL(Help,'N') = 'S'
            ORDER BY Usuario";

            using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@Empresa", empresa);
            using var rd = await cmd.ExecuteReaderAsync();

            while (await rd.ReadAsync())
            {
                list.Add(new UserItem
                {
                    Username = rd["Usuario"]?.ToString() ?? ""
                });
            }

            Console.WriteLine($"🔍 Usuários carregados: {list.Count}");
            return list;
        }
        public async Task TransferirCardAsync(int codigo, string novoUsuario, int empresa)
        {
            using var conn = new SqlConnection(_connection);
            await conn.OpenAsync();

            var sql = @"
        UPDATE CRMC
        SET UsuarioCard = @NovoUsuario,
            DataHoraUltimaGravacao = GETDATE()
        WHERE Codigo = @Codigo AND CodEmp = @Empresa";

            using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@NovoUsuario", novoUsuario.ToUpper());
            cmd.Parameters.AddWithValue("@Codigo", codigo);
            cmd.Parameters.AddWithValue("@Empresa", empresa);

            await cmd.ExecuteNonQueryAsync();
            _monitor.Log(LogCategory.CRM, LogSeverity.Info,
                $"Card #{codigo} transferido para {novoUsuario}");
        }

        public async Task RegistrarWhatsAsync(int codCrm, string usuario)
        {
            using var conn = new SqlConnection(_connection);
            await conn.OpenAsync();

            // Gravada como nota INTERNA (StatusWhatsApp = 'interno') para o
            // EnvioWhatsAppBackgroundService não disparar esse aviso para o lead.
            var sql = @"
        INSERT INTO CRMAnotacao
        (CodCRMC, DataHora, Anotacao, Usuario, EnvioCliente, StatusWhatsApp, LidoSuporte, Alterado, MensagemExcluida, CodEmp)
        SELECT @Cod, GETDATE(), @Texto, @Usuario, 'N', 'interno', 'S', 'N', 'N', C.CodEmp
        FROM CRMC C
        WHERE C.Codigo = @Cod";

            using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@Cod", codCrm);
            cmd.Parameters.AddWithValue("@Usuario", (usuario ?? "").Trim().ToUpper());
            cmd.Parameters.AddWithValue("@Texto",
                $"WhatsApp visualizado pelo usuário {usuario} em {DateTime.Now:dd/MM/yyyy HH:mm}");

            await cmd.ExecuteNonQueryAsync();
        }

        // CORRIGIDO — filtra pelo usuário logado
        public async Task<int> GetQuantidadeCardsNovosAsync(int codEmp, string usuario)
        {
            string sql = @"
SELECT COUNT(1)
FROM CRMC WITH (NOLOCK)
WHERE ISNULL(Novo, 'N') = 'S'
  AND ISNULL(Status, 'ABERTO') = 'ABERTO'
  AND CodEmp = @CodEmp
  AND (
      UPPER(ISNULL(UsuarioCard, '')) = @Usuario
      OR UPPER(ISNULL(UsuarioCard, '')) = 'NOVO'
  )";

            using var con = new SqlConnection(_connection);
            await con.OpenAsync();

            using var cmd = new SqlCommand(sql, con);
            cmd.Parameters.AddWithValue("@CodEmp", codEmp);
            cmd.Parameters.AddWithValue("@Usuario", usuario.Trim().ToUpper());

            return Convert.ToInt32(await cmd.ExecuteScalarAsync());
        }

        public async Task<List<CardModels>> GetCardsAsync(string? usuario = null, int? empresa = null)
        {
            var empId = empresa ?? _userState.CurrentCompanyId;
            var cards = new List<CardModels>();

            using var conn = new SqlConnection(_connection);
            await conn.OpenAsync();

            var sql = @"
SELECT
    c.Codigo, c.Descricao, c.CodCliente, c.NomeCliente, c.EmailCliente,
    c.Telefone, c.Celular, c.Whats, c.Ligacao, c.Telegram,
    c.DataCriacao,
    ISNULL(ua.DataHoraUltimaAnotacao, c.DataHoraUltimaGravacao) AS DataAlteracao,
    c.DataPrevisaoFechamento,
    c.UsuarioCard, c.Status, c.Funil, c.FaixaLead,
    ISNULL(c.Novo, 'N') AS Novo
FROM CRMC c
OUTER APPLY (
    SELECT MAX(a.DataHora) AS DataHoraUltimaAnotacao
    FROM CRMAnotacao a
    WHERE a.CodCRMC = c.Codigo
      AND ISNULL(a.MensagemExcluida, 'N') = 'N'
      AND ISNULL(a.EnvioCliente, 'N') = 'N'
      AND a.Anotacao NOT LIKE 'WhatsApp visualizado pelo usuário%'
) ua
WHERE c.CodEmp = @Empresa";

            if (!string.IsNullOrWhiteSpace(usuario))
                sql += @" AND (
    c.UsuarioCard = @Usuario
    OR UPPER(ISNULL(c.UsuarioCard, '')) = 'NOVO'
)";

            sql += " ORDER BY ISNULL(ua.DataHoraUltimaAnotacao, c.DataHoraUltimaGravacao) DESC";

            using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@Empresa", empId);

            if (!string.IsNullOrWhiteSpace(usuario))
                cmd.Parameters.AddWithValue("@Usuario", usuario.Trim().ToUpper());

            using var reader = await cmd.ExecuteReaderAsync();

            while (await reader.ReadAsync())
            {
                cards.Add(new CardModels
                {
                    Codigo = reader.GetInt32(0),
                    Descricao = reader.IsDBNull(1) ? "" : reader.GetString(1),
                    CodCliente = reader.IsDBNull(2) ? 0 : reader.GetInt32(2),
                    NomeCliente = reader.IsDBNull(3) ? "" : reader.GetString(3),
                    Email = reader.IsDBNull(4) ? "" : reader.GetString(4),
                    Telefone = reader.IsDBNull(5) ? "" : reader.GetString(5),
                    Celular = reader.IsDBNull(6) ? "" : reader.GetString(6),
                    WhatsApp = reader["Whats"].ToString() == "S",
                    Ligacao = reader["Ligacao"].ToString() == "S",
                    Telegram = reader["Telegram"].ToString() == "S",
                    DataCriacao = GetDateSafe(reader, 10),
                    DataAlteracao = reader.IsDBNull(11)
                        ? (DateTime?)null
                        : DateTime.SpecifyKind(reader.GetDateTime(11), DateTimeKind.Local),
                    PrevisaoFechamento = GetDateSafe(reader, 12),
                    Usuario = reader.IsDBNull(13) ? "" : reader.GetString(13),
                    Status = reader.IsDBNull(14) ? "" : reader.GetString(14),
                    Funil = reader.IsDBNull(15) ? "" : reader.GetString(15),
                    FaixaLead = reader.IsDBNull(16) ? "" : reader.GetString(16).Trim().ToUpper(),
                    Novo = reader.IsDBNull(17) ? "" : reader.GetString(17),
                });
            }

            return cards;
        }

        public async Task<List<CardModels>> GetCardsComUltimaMensagemAsync(int? empresa = null)
        {
            var empId = empresa ?? _userState.CurrentCompanyId;
            var cards = new List<CardModels>();

            using var conn = new SqlConnection(_connection);
            await conn.OpenAsync();

            var sql = @"
SELECT 
    c.Codigo,
    c.Descricao,
    c.NomeCliente,
    c.UsuarioCard,
    c.Status,
    c.Funil,
    ISNULL(c.Novo, 'N') AS Novo,
    c.DataHoraUltimaGravacao,
    ua.DataHora AS DataHoraUltimaMensagem,
    ua.Anotacao AS UltimaMensagem
FROM CRMC c
OUTER APPLY
(
    SELECT TOP 1
        a.DataHora,
        a.Anotacao
    FROM CRMAnotacao a
    WHERE a.CodCRMC = c.Codigo
      AND ISNULL(a.EnvioCliente, 'N') = 'S'    -- << add esta linha
      AND ISNULL(a.MensagemExcluida, 'N') = 'N' -- << e esta
    ORDER BY a.DataHora DESC
) ua
WHERE c.CodEmp = @Empresa
  -- Só cards em andamento ou mexidos nos últimos 2 dias (antes trazia a base inteira a cada ciclo)
  AND (
        ISNULL(c.Status, 'ABERTO') NOT IN ('CONCLUIDO', 'PERDIDO', 'FINALIZADO', 'CANCELADO')
     OR c.DataHoraUltimaGravacao >= DATEADD(DAY, -2, GETDATE())
  )
ORDER BY ISNULL(ua.DataHora, c.DataHoraUltimaGravacao) DESC";

            using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@Empresa", empId);

            using var reader = await cmd.ExecuteReaderAsync();

            while (await reader.ReadAsync())
            {
                cards.Add(new CardModels
                {
                    Codigo = reader.GetInt32(0),
                    Descricao = reader.IsDBNull(1) ? "" : reader.GetString(1),
                    NomeCliente = reader.IsDBNull(2) ? "" : reader.GetString(2),
                    Usuario = reader.IsDBNull(3) ? "" : reader.GetString(3),
                    Status = reader.IsDBNull(4) ? "" : reader.GetString(4),
                    Funil = reader.IsDBNull(5) ? "" : reader.GetString(5),
                    Novo = reader.IsDBNull(6) ? "N" : reader.GetString(6),
                    DataAlteracao = reader.IsDBNull(8)
                        ? GetDateSafe(reader, 7)
                        : GetDateSafe(reader, 8),

                    // usa DataAlteracao como data da última mensagem para notificação
                    DescricaoUltimaMensagem = reader.IsDBNull(9) ? "" : reader.GetString(9)
                });
            }

            return cards;
        }

        public async Task<AnotacaoModel?> GetUltimaMensagemClienteAsync(int codCrm)
        {
            using var conn = new SqlConnection(_connection);
            await conn.OpenAsync();

            var sql = @"
        SELECT TOP 1
            DataHora, Anotacao, Funil, EnvioCliente,
            StatusWhatsApp, CaminhoImagem, NomeImagem,
            CASE WHEN Audio IS NOT NULL THEN 'audio' END AS Audio, AudioMimeType, Alterado, MensagemExcluida, Usuario
        FROM CRMAnotacao
        WHERE CodCRMC = @CodCRMC
          AND ISNULL(MensagemExcluida,'N') = 'N'
          AND ISNULL(EnvioCliente,'N') = 'S'     -- << só mensagens do cliente
        ORDER BY DataHora DESC";

            using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("@CodCRMC", codCrm);

            using var rd = await cmd.ExecuteReaderAsync();
            if (!await rd.ReadAsync()) return null;

            return new AnotacaoModel
            {
                DataHora = rd.GetDateTime(rd.GetOrdinal("DataHora")),
                Texto = rd["Anotacao"]?.ToString() ?? "",
                Funil = rd["Funil"]?.ToString() ?? "",
                EnvioCliente = rd["EnvioCliente"]?.ToString() ?? "",
                StatusWhatsApp = rd["StatusWhatsApp"]?.ToString() ?? "",
                CaminhoImagem = rd["CaminhoImagem"]?.ToString() ?? "",
                NomeImagem = rd["NomeImagem"]?.ToString() ?? "",
                Audio = rd["Audio"]?.ToString() ?? "",
                AudioMimeType = rd["AudioMimeType"]?.ToString() ?? "",
                Alterado = rd["Alterado"]?.ToString() ?? "N",
                MensagemExcluida = rd["MensagemExcluida"]?.ToString() ?? "N",
                Usuario = rd["Usuario"]?.ToString() ?? "",
            };
        }

        public async Task<Dictionary<int, AnotacaoModel>> GetUltimasMensagensClienteAsync(List<int> codigos)
        {
            var resultado = new Dictionary<int, AnotacaoModel>();

            if (codigos == null || codigos.Count == 0)
                return resultado;

            // O SQL Server aceita no máximo 2100 parâmetros por comando:
            // consulta em lotes de 1000 para não quebrar quando a base cresce.
            var distintos = codigos.Distinct().ToList();
            for (int i = 0; i < distintos.Count; i += 1000)
            {
                var lote = distintos.Skip(i).Take(1000).ToList();
                var parcial = await GetUltimasMensagensClienteLoteAsync(lote);
                foreach (var kv in parcial)
                    resultado.TryAdd(kv.Key, kv.Value);
            }

            return resultado;
        }

        private async Task<Dictionary<int, AnotacaoModel>> GetUltimasMensagensClienteLoteAsync(List<int> codigos)
        {
            var resultado = new Dictionary<int, AnotacaoModel>();

            if (codigos == null || codigos.Count == 0)
                return resultado;

            using var conn = new SqlConnection(_connection);
            await conn.OpenAsync();

            // Monta lista de parâmetros @C0, @C1, ... para o IN
            var nomesParam = codigos.Select((_, i) => "@C" + i).ToList();

            var sql = $@"
SELECT
    d.CodCRMC,
    d.DataHora,
    d.Anotacao,
    d.Funil,
    d.EnvioCliente,
    d.StatusWhatsApp,
    d.CaminhoImagem,
    d.NomeImagem,
    CASE WHEN d.Audio IS NOT NULL THEN 'audio' END AS Audio,
    d.AudioMimeType,
    d.Alterado,
    d.MensagemExcluida,
    d.Usuario
FROM CRMAnotacao d
INNER JOIN (
    SELECT CodCRMC, MAX(DataHora) AS MaxData
    FROM CRMAnotacao
    WHERE ISNULL(MensagemExcluida,'N') = 'N'
      AND ISNULL(EnvioCliente,'N') = 'S'
      AND CodCRMC IN ({string.Join(",", nomesParam)})
    GROUP BY CodCRMC
) ult ON ult.CodCRMC = d.CodCRMC AND ult.MaxData = d.DataHora
WHERE ISNULL(d.MensagemExcluida,'N') = 'N'
  AND ISNULL(d.EnvioCliente,'N') = 'S'";

            using var cmd = new SqlCommand(sql, conn);
            for (int i = 0; i < codigos.Count; i++)
                cmd.Parameters.AddWithValue(nomesParam[i], codigos[i]);

            using var rd = await cmd.ExecuteReaderAsync();
            while (await rd.ReadAsync())
            {
                var cod = rd.GetInt32(rd.GetOrdinal("CodCRMC"));

                // Se houver empate de DataHora, mantém o primeiro (já é suficiente para notificação)
                if (resultado.ContainsKey(cod))
                    continue;

                resultado[cod] = new AnotacaoModel
                {
                    DataHora = rd.GetDateTime(rd.GetOrdinal("DataHora")),
                    Texto = rd["Anotacao"]?.ToString() ?? "",
                    Funil = rd["Funil"]?.ToString() ?? "",
                    EnvioCliente = rd["EnvioCliente"]?.ToString() ?? "",
                    StatusWhatsApp = rd["StatusWhatsApp"]?.ToString() ?? "",
                    CaminhoImagem = rd["CaminhoImagem"]?.ToString() ?? "",
                    NomeImagem = rd["NomeImagem"]?.ToString() ?? "",
                    Audio = rd["Audio"]?.ToString() ?? "",
                    AudioMimeType = rd["AudioMimeType"]?.ToString() ?? "",
                    Alterado = rd["Alterado"]?.ToString() ?? "N",
                    MensagemExcluida = rd["MensagemExcluida"]?.ToString() ?? "N",
                    Usuario = rd["Usuario"]?.ToString() ?? ""
                };
            }

            return resultado;
        }

        /// <summary>
        /// Edita o texto de uma mensagem do card (somente mensagens do próprio usuário, não enviadas pelo cliente).
        /// Mesmo critério do TicketService.EditarMensagemAsync.
        /// </summary>
        public async Task EditarAnotacaoAsync(int codigoAnotacao, int codCrm, string novoTexto, string usuario)
        {
            if (string.IsNullOrWhiteSpace(novoTexto))
                throw new Exception("A mensagem não pode ficar vazia.");

            using var conn = new SqlConnection(_connection);
            await conn.OpenAsync();

            using var cmd = new SqlCommand(@"
UPDATE CRMAnotacao
SET Anotacao = @Texto,
    Alterado = 'S'
WHERE Codigo  = @Codigo
  AND CodCRMC = @CodCRMC
  AND UPPER(ISNULL(Usuario, '')) = UPPER(@Usuario)
  AND ISNULL(EnvioCliente, 'N') <> 'S'
  AND ISNULL(MensagemExcluida, 'N') <> 'S'
  AND ISNULL(Anotacao, '') <> ''
  AND Audio IS NULL", conn);

            cmd.Parameters.Add("@Texto", SqlDbType.NVarChar, -1).Value = novoTexto.Trim(); // NVarChar: preserva emojis
            cmd.Parameters.AddWithValue("@Codigo", codigoAnotacao);
            cmd.Parameters.AddWithValue("@CodCRMC", codCrm);
            cmd.Parameters.AddWithValue("@Usuario", (usuario ?? "").Trim());

            if (await cmd.ExecuteNonQueryAsync() == 0)
                throw new Exception("Essa mensagem não pode ser editada.");

            _monitor.Log(LogCategory.CRM, LogSeverity.Info,
                $"Anotação #{codigoAnotacao} do card #{codCrm} editada por {usuario}");
        }

        /// <summary>
        /// Marca uma mensagem do card como excluída (não apaga do banco). Mensagens do cliente não podem ser excluídas.
        /// </summary>
        public async Task ExcluirAnotacaoAsync(int codigoAnotacao, int codCrm)
        {
            using var conn = new SqlConnection(_connection);
            await conn.OpenAsync();

            using var cmd = new SqlCommand(@"
UPDATE CRMAnotacao
SET MensagemExcluida = 'S'
WHERE Codigo  = @Codigo
  AND CodCRMC = @CodCRMC
  AND ISNULL(EnvioCliente, 'N') <> 'S'", conn);

            cmd.Parameters.AddWithValue("@Codigo", codigoAnotacao);
            cmd.Parameters.AddWithValue("@CodCRMC", codCrm);

            if (await cmd.ExecuteNonQueryAsync() == 0)
                throw new Exception("Essa mensagem não pode ser excluída.");
        }

        /// <summary>
        /// "Criar Ticket no Suporte" a partir do card do comercial.
        ///   • Abre o ticket do jeito do suporte: empresa do card, setor Suporte, tipo WhatsApp (ou Chamado
        ///     se o card não tiver WhatsApp), cliente vinculado e telefone do card.
        ///   • Se o número já tem ticket aberto, não duplica: o resumo entra nesse ticket.
        ///   • O resumo do card vai SEMPRE como NOTA INTERNA (Interno = 'S', StatusWhatsApp = 'interno',
        ///     WhatsAppEnviado = 'S'): aparece só para o atendente e nunca é enviado ao cliente.
        ///   • Registra no card (nota interna) qual ticket foi aberto.
        /// </summary>
        public async Task<TicketDoCardResultado> CriarTicketAPartirDoCardAsync(
            int codCard,
            string usuarioResponsavel,
            int empresa,
            string? usuarioCriador = null)
        {
            var responsavel = string.IsNullOrWhiteSpace(usuarioResponsavel)
                ? "NOVO"
                : usuarioResponsavel.Trim().ToUpper();
            var criador = string.IsNullOrWhiteSpace(usuarioCriador)
                ? (_userState.CurrentUser ?? "").Trim().ToUpper()
                : usuarioCriador.Trim().ToUpper();
            if (string.IsNullOrWhiteSpace(criador)) criador = responsavel;

            try
            {
                using var conn = new SqlConnection(_connection);
                await conn.OpenAsync();
                using var tx = conn.BeginTransaction();

                // -- 1. Cabeçalho do card ---------------------------------------------
                string descricao, telefone, nomeCliente, funil, responsavelCard;
                int codCliente;

                using (var cmd = new SqlCommand(@"
SELECT ISNULL(Descricao, ''),
       COALESCE(NULLIF(LTRIM(RTRIM(TelefoneWhatsApp)), ''), NULLIF(LTRIM(RTRIM(Celular)), ''), ''),
       ISNULL(NomeCliente, ''),
       ISNULL(CodCliente, 0),
       ISNULL(Funil, ''),
       ISNULL(UsuarioCard, '')
FROM CRMC
WHERE Codigo = @Cod AND CodEmp = @Emp", conn, tx))
                {
                    cmd.Parameters.AddWithValue("@Cod", codCard);
                    cmd.Parameters.AddWithValue("@Emp", empresa);
                    using var rd = await cmd.ExecuteReaderAsync();
                    if (!await rd.ReadAsync())
                        throw new Exception("Card não encontrado.");
                    descricao = rd.GetString(0).Trim();
                    telefone = rd.GetString(1);
                    nomeCliente = rd.GetString(2).Trim();
                    codCliente = rd.GetInt32(3);
                    funil = rd.GetString(4).Trim();
                    responsavelCard = rd.GetString(5).Trim();
                }

                var digitosTel = new string(telefone.Where(char.IsDigit).ToArray());
                var temWhatsApp = digitosTel.Length >= 10;
                if (temWhatsApp) telefone = TelefoneBR.Normalizar(telefone);

                var variantes = temWhatsApp ? TelefoneBR.GerarVariantes(telefone) : new List<string>();
                var pTel = variantes.Select((_, i) => "@T" + i).ToList();
                var inTel = string.Join(",", pTel);
                void AddTel(SqlCommand c) { for (int i = 0; i < variantes.Count; i++) c.Parameters.AddWithValue(pTel[i], variantes[i]); }

                // -- 2. Sem cliente no card: tenta achar pelo telefone no cadastro ----
                if (codCliente <= 0 && variantes.Count > 0)
                {
                    using var cmd = new SqlCommand($@"
SELECT TOP 1 Codigo FROM Cliente
WHERE CodEmp = @Emp
  AND ({CR_LIMPA_CEL} IN ({inTel}) OR {CR_LIMPA_TEL} IN ({inTel}))
ORDER BY Codigo DESC", conn, tx);
                    cmd.Parameters.AddWithValue("@Emp", empresa);
                    AddTel(cmd);
                    var r = await cmd.ExecuteScalarAsync();
                    if (r != null && r != DBNull.Value) codCliente = Convert.ToInt32(r);
                }

                // -- 3. Número já tem ticket aberto no suporte? Usa ele (não duplica) --
                int codTicket = 0;
                if (variantes.Count > 0)
                {
                    using var cmd = new SqlCommand($@"
SELECT TOP 1 Codigo FROM TicketChamadoC
WHERE CodEmp = @Emp
  AND ISNULL(CodSituacao, 1) <> 3
  AND ISNULL(ChatInterno, 'N') <> 'S'
  AND {CR_LIMPA_WA} IN ({inTel})
ORDER BY Codigo DESC", conn, tx);
                    cmd.Parameters.AddWithValue("@Emp", empresa);
                    AddTel(cmd);
                    var r = await cmd.ExecuteScalarAsync();
                    if (r != null && r != DBNull.Value) codTicket = Convert.ToInt32(r);
                }
                var reaproveitado = codTicket > 0;

                // -- 4. Resumo do card (últimas 30 mensagens, em ordem) ----------------
                var linhas = new List<string>();
                using (var cmd = new SqlCommand(@"
SELECT X.Usuario, X.Anotacao, X.DataHora, X.EnvioCliente, X.TemImagem, X.TemAudio
FROM (
    SELECT TOP 30
        ISNULL(Usuario, '') AS Usuario,
        ISNULL(Anotacao, '') AS Anotacao,
        DataHora,
        ISNULL(EnvioCliente, 'N') AS EnvioCliente,
        CASE WHEN Imagem IS NOT NULL THEN 1 ELSE 0 END AS TemImagem,
        CASE WHEN Audio IS NOT NULL THEN 1 ELSE 0 END AS TemAudio,
        Codigo
    FROM CRMAnotacao
    WHERE CodCRMC = @Cod
      AND ISNULL(MensagemExcluida, 'N') = 'N'
      AND ISNULL(StatusWhatsApp, '') <> 'interno'
      AND ISNULL(Anotacao, '') NOT LIKE 'WhatsApp visualizado pelo usuário%'
      AND (ISNULL(Anotacao, '') <> '' OR Imagem IS NOT NULL OR Audio IS NOT NULL)
    ORDER BY DataHora DESC, Codigo DESC
) X
ORDER BY X.DataHora ASC, X.Codigo ASC", conn, tx))
                {
                    cmd.Parameters.AddWithValue("@Cod", codCard);
                    using var rd = await cmd.ExecuteReaderAsync();
                    while (await rd.ReadAsync())
                    {
                        var deCliente = rd.GetString(3) == "S";
                        var origem = deCliente
                            ? (string.IsNullOrWhiteSpace(descricao) ? "Cliente" : descricao)
                            : (string.IsNullOrWhiteSpace(rd.GetString(0)) ? "Comercial" : rd.GetString(0).Trim());
                        var texto = rd.GetString(1).Trim();
                        if (texto.Length == 0)
                            texto = rd.GetInt32(5) == 1 ? "[áudio]" : rd.GetInt32(4) == 1 ? "[arquivo/imagem]" : "";
                        if (texto.Length > 400) texto = texto[..400] + "...";
                        linhas.Add($"[{rd.GetDateTime(2):dd/MM HH:mm}] {origem}: {texto}");
                    }
                }

                var cab = new System.Text.StringBuilder();
                cab.AppendLine("🔒 NOTA INTERNA — resumo do comercial (não é enviado ao cliente)");
                cab.AppendLine($"Card #{codCard}: {(string.IsNullOrWhiteSpace(descricao) ? "(sem nome)" : descricao)}");
                if (!string.IsNullOrWhiteSpace(nomeCliente) && !nomeCliente.Equals(descricao, StringComparison.OrdinalIgnoreCase))
                    cab.AppendLine($"Cliente: {nomeCliente}");
                if (temWhatsApp) cab.AppendLine($"WhatsApp: {telefone}");
                if (!string.IsNullOrWhiteSpace(funil)) cab.AppendLine($"Funil: {NomeFunilResumo(funil)}");
                if (!string.IsNullOrWhiteSpace(responsavelCard)) cab.AppendLine($"Responsável no comercial: {responsavelCard}");
                cab.AppendLine($"Enviado ao suporte por: {criador}");
                cab.AppendLine();
                cab.Append(linhas.Count > 0
                    ? "📋 Conversa no comercial:\n" + string.Join("\n", linhas)
                    : "📋 Card sem histórico de mensagens.");
                var resumo = cab.ToString();

                // -- 5. Cria o ticket (quando não havia um aberto) ---------------------
                if (!reaproveitado)
                {
                    var assunto = $"[CRM] {(string.IsNullOrWhiteSpace(descricao) ? telefone : descricao)}";
                    if (assunto.Length > 150) assunto = assunto[..150];

                    var nomeContato = !string.IsNullOrWhiteSpace(descricao) ? descricao
                                    : !string.IsNullOrWhiteSpace(nomeCliente) ? nomeCliente
                                    : telefone;
                    if (nomeContato.Length > 50) nomeContato = nomeContato[..50];

                    // TicketChamadoC tem trigger (trg_TicketChamadoC_CodEmp): o OUTPUT precisa de INTO
                    using var cmd = new SqlCommand(@"
DECLARE @NovoTicket TABLE (Codigo INT);

INSERT INTO TicketChamadoC
(
    CodEmp, Status, CodSetor, CodCategoria,
    DataAbertura, DataHoraAbertura,
    Usuario, UsuarioUltimaGravacao, DataHoraUltimaGravacao,
    CodCliente, Assunto, CodSituacao, Novo, CodTipo, Prioridade,
    UsuarioAbertura, EnvioMassa, TelefoneWhatsApp
)
OUTPUT INSERTED.Codigo INTO @NovoTicket (Codigo)
VALUES
(
    @Emp, 1, 1, NULL,
    CAST(GETDATE() AS DATE), GETDATE(),
    @Usuario, @Criador, GETDATE(),
    @CodCliente, @Assunto, 1, 'S', @CodTipo, 2,
    @UsuarioAbertura, 'N', @Telefone
);

SELECT Codigo FROM @NovoTicket;", conn, tx);
                    cmd.Parameters.AddWithValue("@Emp", empresa);
                    cmd.Parameters.AddWithValue("@Usuario", responsavel);
                    cmd.Parameters.AddWithValue("@Criador", criador);
                    cmd.Parameters.Add("@CodCliente", System.Data.SqlDbType.Int).Value =
                        codCliente > 0 ? codCliente : DBNull.Value;
                    cmd.Parameters.AddWithValue("@Assunto", assunto);
                    cmd.Parameters.AddWithValue("@CodTipo", temWhatsApp ? 5 : 4);   // 5 = WhatsApp, 4 = Chamado
                    cmd.Parameters.AddWithValue("@UsuarioAbertura", nomeContato);
                    cmd.Parameters.Add("@Telefone", System.Data.SqlDbType.VarChar, 30).Value =
                        temWhatsApp ? telefone : DBNull.Value;

                    codTicket = Convert.ToInt32(await cmd.ExecuteScalarAsync());
                }
                else
                {
                    // Ticket já aberto: avisa a equipe e vincula o cliente se ainda não tinha
                    using var cmd = new SqlCommand(@"
UPDATE TicketChamadoC
SET Novo = 'S',
    UsuarioUltimaGravacao = @Criador,
    DataHoraUltimaGravacao = GETDATE(),
    CodCliente = CASE WHEN ISNULL(CodCliente, 0) = 0 AND @CodCliente > 0 THEN @CodCliente ELSE CodCliente END
WHERE Codigo = @Cod AND CodEmp = @Emp", conn, tx);
                    cmd.Parameters.AddWithValue("@Criador", criador);
                    cmd.Parameters.AddWithValue("@CodCliente", codCliente);
                    cmd.Parameters.AddWithValue("@Cod", codTicket);
                    cmd.Parameters.AddWithValue("@Emp", empresa);
                    await cmd.ExecuteNonQueryAsync();
                }

                // -- 6. Resumo como NOTA INTERNA (nunca vai para o WhatsApp) -----------
                using (var cmd = new SqlCommand(@"
INSERT INTO TicketChamadoD
(CodEmp, CodTicketChamadoC, Anotacao, DataHora, Usuario,
 LidoSuporte, EnvioCliente, TelefoneWhatsApp, CodInstancia,
 StatusWhatsApp, WhatsAppEnviado, Interno, MensagemExcluida)
VALUES
(@Emp, @Cod, @Texto, GETDATE(), @Usuario,
 'N', 'N', NULL, NULL,
 'interno', 'S', 'S', 'N')", conn, tx))
                {
                    cmd.Parameters.AddWithValue("@Emp", empresa);
                    cmd.Parameters.AddWithValue("@Cod", codTicket);
                    cmd.Parameters.AddWithValue("@Texto", resumo);
                    cmd.Parameters.AddWithValue("@Usuario", criador);
                    await cmd.ExecuteNonQueryAsync();
                }

                // -- 7. Registra no card (nota interna, também não vai para o cliente) --
                using (var cmd = new SqlCommand(@"
INSERT INTO CRMAnotacao
(CodCRMC, DataHora, Anotacao, Usuario, EnvioCliente, StatusWhatsApp, WhatsAppEnviado, LidoSuporte, Alterado, MensagemExcluida, CodEmp)
VALUES
(@Cod, GETDATE(), @Texto, @Usuario, 'N', 'interno', 'S', 'S', 'N', 'N', @Emp)", conn, tx))
                {
                    cmd.Parameters.AddWithValue("@Cod", codCard);
                    cmd.Parameters.AddWithValue("@Emp", empresa);
                    cmd.Parameters.AddWithValue("@Usuario", criador);
                    cmd.Parameters.AddWithValue("@Texto", reaproveitado
                        ? $"🎫 Resumo enviado para o ticket #{codTicket} (já estava aberto no suporte)."
                        : $"🎫 Ticket #{codTicket} criado no suporte (responsável: {responsavel}).");
                    await cmd.ExecuteNonQueryAsync();
                }

                tx.Commit();

                _monitor.Log(LogCategory.CRM, LogSeverity.Success,
                    reaproveitado
                        ? $"Resumo do card #{codCard} adicionado ao ticket aberto #{codTicket}"
                        : $"Ticket #{codTicket} criado a partir do card #{codCard}",
                    $"responsavel={responsavel} criador={criador}");

                return new TicketDoCardResultado(codTicket, reaproveitado);
            }
            catch (Exception ex)
            {
                _monitor.LogException(LogCategory.CRM, ex,
                    $"CriarTicketAPartirDoCardAsync card #{codCard} responsavel={responsavel}");
                throw; // repropaga para o Card.razor tratar e exibir a mensagem de erro
            }
        }

        private static string NomeFunilResumo(string funil) => funil.Trim().ToUpperInvariant() switch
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
    }
}
