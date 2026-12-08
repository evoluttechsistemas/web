using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace EvolutCRM.Services
{
    public class MonitorBackupModel
    {
        public int CodCliente { get; set; }
        public string Cnpj { get; set; } = "";
        public string NomeCliente { get; set; } = "";
        public string Apelido { get; set; } = "";
        public DateTime? DataHoraUltimaSincronizacao { get; set; }
        public string Arquivo { get; set; } = "";
        public long TamanhoBytes { get; set; }
        public string Computador { get; set; } = "";
        public string VersaoSistema { get; set; } = "";
        public int QuantidadeSincronizacoes { get; set; }
        public StatusBackup Status { get; set; }
        public bool ConfirmadoNoFtp { get; set; }
    }

    public class ClienteSemBackupModel
    {
        public int CodCliente { get; set; }
        public string NomeCliente { get; set; } = "";
        public string Apelido { get; set; } = "";
        public string Cnpj { get; set; } = "";
    }

    public enum StatusBackup
    {
        EmCurso,
        Ok,
        Atencao,
        Critico,
        SemBackup
    }

    public class MonitorBackupService
    {
        private const string VinculoBackupCliente = @"
            b.CodEmp = c.CodEmp
            AND (
                (NULLIF(b.CnpjLimpo, '') IS NOT NULL
                    AND (c.CnpjLimpo = b.CnpjLimpo OR c.CpfLimpo = b.CnpjLimpo))
                OR (NULLIF(b.CnpjLimpo, '') IS NULL AND b.CodCliente = c.Codigo)
            )";

        private readonly string _conn;
        private readonly BackupFtpService _ftp;
        private static readonly ConcurrentDictionary<int, (List<MonitorBackupModel> dados, DateTime expira)> _cacheBackups = new();
        private static readonly SemaphoreSlim _lockBackups = new(1, 1);
        public MonitorBackupService(IConfiguration config, BackupFtpService ftp)
        {
            _conn = config.GetConnectionString("Connection")!;
            _ftp = ftp;
        }

        public static bool PodeConfirmarArquivo(BackupFtpItem arquivo, DateTime agora) =>
            !arquivo.Pasta && arquivo.Tamanho > 0 && arquivo.Modificado is DateTime data && data <= agora
            && arquivo.Caminho.Length is > 0 and <= 1024 && arquivo.Nome.Length is > 0 and <= 260;

        public async Task RegistrarConfirmacaoFtpAsync(int codEmp, int codCliente, string usuario,
            BackupFtpItem selecionado, string? nomeBusca)
        {
            if (codEmp <= 0 || codCliente <= 0 || string.IsNullOrWhiteSpace(usuario) || usuario.Trim().Length > 100)
                throw new InvalidOperationException("O cliente ou o usuário da confirmação é inválido.");

            var arquivos = string.IsNullOrWhiteSpace(nomeBusca)
                ? (await _ftp.ListarDoClienteAsync(codCliente, codEmp, forcar: true)).Arquivos
                : await _ftp.BuscarPorNomeExatoAsync(nomeBusca, forcar: true);
            var arquivo = arquivos.FirstOrDefault(x => x.Caminho == selecionado.Caminho
                && x.Modificado == selecionado.Modificado && x.Tamanho == selecionado.Tamanho);
            if (arquivo == null || !PodeConfirmarArquivo(arquivo, DateTime.Now))
                throw new InvalidOperationException("O arquivo mudou, foi removido ou está sem uma data válida. Consulte o FTP novamente.");

            const string sql = @"
IF NOT EXISTS (SELECT 1 FROM dbo.Cliente
               WHERE CodEmp = @CodEmp AND Codigo = @CodCliente AND ClienteMensalista = 'S')
BEGIN
    SELECT -1;
    RETURN;
END;
INSERT INTO dbo.BackupConfirmacaoFtp
    (CodEmp, CodCliente, DataArquivo, HashCaminho, Caminho, Arquivo, TamanhoBytes, ConfirmadoPor)
SELECT @CodEmp, @CodCliente, @DataArquivo, @HashCaminho, @Caminho, @Arquivo, @TamanhoBytes, @Usuario
WHERE NOT EXISTS (
    SELECT 1 FROM dbo.BackupConfirmacaoFtp WITH (UPDLOCK, HOLDLOCK)
    WHERE CodEmp = @CodEmp AND CodCliente = @CodCliente AND DataArquivo = @DataArquivo
      AND HashCaminho = @HashCaminho AND TamanhoBytes = @TamanhoBytes
);
SELECT @@ROWCOUNT;";

            await _lockBackups.WaitAsync();
            try
            {
                await using var con = new SqlConnection(_conn);
                await using var cmd = new SqlCommand(sql, con);
                cmd.Parameters.Add("@CodEmp", SqlDbType.Int).Value = codEmp;
                cmd.Parameters.Add("@CodCliente", SqlDbType.Int).Value = codCliente;
                cmd.Parameters.Add("@DataArquivo", SqlDbType.DateTime2).Value = arquivo.Modificado!.Value;
                cmd.Parameters["@DataArquivo"].Scale = 0;
                cmd.Parameters.Add("@HashCaminho", SqlDbType.Binary, 32).Value = SHA256.HashData(Encoding.UTF8.GetBytes(arquivo.Caminho));
                cmd.Parameters.Add("@Caminho", SqlDbType.NVarChar, 1024).Value = arquivo.Caminho;
                cmd.Parameters.Add("@Arquivo", SqlDbType.NVarChar, 260).Value = arquivo.Nome;
                cmd.Parameters.Add("@TamanhoBytes", SqlDbType.BigInt).Value = arquivo.Tamanho;
                cmd.Parameters.Add("@Usuario", SqlDbType.NVarChar, 100).Value = usuario.Trim();
                await con.OpenAsync();
                if (Convert.ToInt32(await cmd.ExecuteScalarAsync()) == -1)
                    throw new InvalidOperationException("Este cliente não está disponível no monitor da empresa atual.");

                _cacheBackups.TryRemove(codEmp, out _);
            }
            finally { _lockBackups.Release(); }
        }

        public async Task<List<MonitorBackupModel>> ObterStatusBackupsAsync(int codEmp)
        {
            var ttl = TimeSpan.FromSeconds(25);

            if (_cacheBackups.TryGetValue(codEmp, out var cached) && DateTime.Now < cached.expira)
                return cached.dados;

            await _lockBackups.WaitAsync();
            try
            {
                if (_cacheBackups.TryGetValue(codEmp, out cached) && DateTime.Now < cached.expira)
                    return cached.dados;

                var lista = await ConsultarBackupsNoBancoAsync(codEmp);
                _cacheBackups[codEmp] = (lista, DateTime.Now.Add(ttl));
                return lista;
            }
            finally { _lockBackups.Release(); }
        }

        private async Task<List<MonitorBackupModel>> ConsultarBackupsNoBancoAsync(int codEmp)
        {
            var lista = new List<MonitorBackupModel>();
            var agora = DateTime.Now;

            const string sql = $@"
SELECT c.Codigo AS CodCliente,
       COALESCE(NULLIF(c.Cnpj, ''), c.Cpf, '') AS Cnpj,
       c.Nome AS NomeCliente, ISNULL(c.Apelido, '') AS Apelido,
       CASE WHEN origem.Ftp = 1 THEN f.DataArquivo ELSE b.DataHoraUltimaSincronizacao END AS DataHoraUltimaSincronizacao,
       CASE WHEN origem.Ftp = 1 THEN f.Arquivo ELSE b.Arquivo END AS Arquivo,
       CASE WHEN origem.Ftp = 1 THEN f.TamanhoBytes ELSE b.TamanhoBytes END AS TamanhoBytes,
       CASE WHEN origem.Ftp = 0 THEN b.Computador END AS Computador,
       CASE WHEN origem.Ftp = 0 THEN b.VersaoSistema END AS VersaoSistema,
       b.QuantidadeSincronizacoes, origem.Ftp AS ConfirmadoNoFtp
FROM Cliente c
OUTER APPLY (
    SELECT TOP 1 b.DataHoraUltimaSincronizacao, b.Arquivo, b.TamanhoBytes, b.Computador,
           b.VersaoSistema, SUM(b.QuantidadeSincronizacoes) OVER () AS QuantidadeSincronizacoes
    FROM ControleBackupCliente b
    WHERE {VinculoBackupCliente}
    ORDER BY b.DataHoraUltimaSincronizacao DESC, b.Arquivo
) b
OUTER APPLY (
    SELECT TOP 1 f.DataArquivo, f.Arquivo, f.TamanhoBytes
    FROM dbo.BackupConfirmacaoFtp f
    WHERE f.CodEmp = c.CodEmp AND f.CodCliente = c.Codigo
    ORDER BY f.DataArquivo DESC, f.Codigo DESC
) f
CROSS APPLY (
    SELECT CAST(CASE WHEN f.DataArquivo IS NOT NULL AND
        (b.DataHoraUltimaSincronizacao IS NULL OR f.DataArquivo > b.DataHoraUltimaSincronizacao)
        THEN 1 ELSE 0 END AS BIT) AS Ftp
) origem
WHERE c.CodEmp = @CodEmp AND c.ClienteMensalista = 'S'
  AND (b.DataHoraUltimaSincronizacao IS NOT NULL OR f.DataArquivo IS NOT NULL)
ORDER BY DataHoraUltimaSincronizacao ASC";

            await using var con = new SqlConnection(_conn);
            await using var cmd = new SqlCommand(sql, con);
            cmd.Parameters.AddWithValue("@CodEmp", codEmp);

            await con.OpenAsync();
            await using var rd = await cmd.ExecuteReaderAsync();

            while (await rd.ReadAsync())
            {
                DateTime? ultima = rd.IsDBNull("DataHoraUltimaSincronizacao")
                    ? null
                    : rd.GetDateTime("DataHoraUltimaSincronizacao");
                var confirmadoNoFtp = rd.GetBoolean("ConfirmadoNoFtp");

                lista.Add(new MonitorBackupModel
                {
                    CodCliente = rd.IsDBNull("CodCliente") ? 0 : int.TryParse(rd["CodCliente"]?.ToString(), out var cod) ? cod : 0,
                    Cnpj = rd.IsDBNull("Cnpj") ? "" : rd.GetString("Cnpj"),
                    NomeCliente = rd.IsDBNull("NomeCliente") ? "" : rd.GetString("NomeCliente"), 
                    Apelido = rd.IsDBNull("Apelido") ? "" : rd.GetString("Apelido"),
                    DataHoraUltimaSincronizacao = ultima,
                    Arquivo = rd.IsDBNull("Arquivo") ? "" : rd.GetString("Arquivo"),
                    TamanhoBytes = rd.IsDBNull("TamanhoBytes") ? 0 : rd.GetInt64("TamanhoBytes"),
                    Computador = rd.IsDBNull("Computador") ? "" : rd.GetString("Computador"),
                    VersaoSistema = rd.IsDBNull("VersaoSistema") ? "" : rd["VersaoSistema"]?.ToString() ?? "",
                    QuantidadeSincronizacoes = rd.IsDBNull("QuantidadeSincronizacoes") ? 0 : Convert.ToInt32(rd["QuantidadeSincronizacoes"]),
                    Status = ClassificarStatus(ultima, agora, confirmadoNoFtp),
                    ConfirmadoNoFtp = confirmadoNoFtp
                });
            }

            return lista;
        }

        public static StatusBackup ClassificarStatus(DateTime? ultima, DateTime agora, bool confirmadoNoFtp = false)
        {
            if (ultima == null) return StatusBackup.SemBackup;
            var diff = agora - ultima.Value;
            if (!confirmadoNoFtp && diff.TotalMinutes <= 5) return StatusBackup.EmCurso;
            if (diff.TotalHours <= 24) return StatusBackup.Ok;
            if (diff.TotalDays <= 2) return StatusBackup.Atencao;
            if (diff.TotalDays < 5) return StatusBackup.Critico;
            return StatusBackup.SemBackup;
        }

        public async Task<List<MonitorBackupModel>> ObterClientesParaAlertaAsync(int codEmp)
        {
            var todos = await ObterStatusBackupsAsync(codEmp);
            return todos
                .Where(x => x.Status == StatusBackup.Critico || x.Status == StatusBackup.SemBackup)
                .ToList();
        }

        public async Task<List<ClienteSemBackupModel>> ObterClientesSemBackupAsync(int codEmp)
        {
            var lista = new List<ClienteSemBackupModel>();

            const string sql = $@"
SELECT
    c.Codigo                         AS CodCliente,
    c.Nome                           AS NomeCliente,
    c.Apelido                        AS Apelido,
    ISNULL(NULLIF(c.Cnpj,''), c.Cpf) AS Cnpj
FROM Cliente c
WHERE c.CodEmp = @CodEmp
  AND c.ClienteMensalista = 'S'
  AND NOT EXISTS (
      SELECT 1
      FROM ControleBackupCliente b
      WHERE {VinculoBackupCliente}
        AND b.DataHoraUltimaSincronizacao IS NOT NULL
  )
  AND NOT EXISTS (
      SELECT 1 FROM dbo.BackupConfirmacaoFtp f
      WHERE f.CodEmp = c.CodEmp AND f.CodCliente = c.Codigo
  )
ORDER BY c.Nome ASC";

            await using var con = new SqlConnection(_conn);
            await using var cmd = new SqlCommand(sql, con);
            cmd.Parameters.AddWithValue("@CodEmp", codEmp);

            await con.OpenAsync();
            await using var rd = await cmd.ExecuteReaderAsync();

            while (await rd.ReadAsync())
            {
                lista.Add(new ClienteSemBackupModel
                {
                    CodCliente = rd.IsDBNull("CodCliente") ? 0 : rd.GetInt32("CodCliente"),
                    NomeCliente = rd.IsDBNull("NomeCliente") ? "" : rd.GetString("NomeCliente"),
                    Apelido = rd.IsDBNull("Apelido") ? "" : rd.GetString("Apelido"),
                    Cnpj = rd.IsDBNull("Cnpj") ? "" : rd.GetString("Cnpj"),
                });
            }

            return lista;
        }
    }
}
