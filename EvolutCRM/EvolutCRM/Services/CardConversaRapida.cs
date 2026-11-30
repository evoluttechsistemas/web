using EvolutCRM.Helpers;
using Microsoft.Data.SqlClient;

namespace EvolutCRM.Services
{
    /// <summary>Card encontrado na "Conversa rápida" do comercial (botão WhatsApp do funil).</summary>
    public sealed record ConversaRapidaCard(
        int Codigo,
        string Descricao,
        string NomeCliente,
        string Telefone,
        string Status,
        string Funil,
        string Responsavel,
        DateTime? UltimaGravacao,
        bool Ativa);

    /// <summary>
    /// Conversa rápida do comercial: achar o card do número (mesma regra do webhook do WhatsApp)
    /// ou abrir um lead novo, igual ao "WhatsApp" rápido da tela de tickets.
    /// </summary>
    public partial class CardService
    {
        private const string CR_LIMPA_WA =
            "REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(ISNULL(TelefoneWhatsApp,''),'(',''),')',''),'-',''),' ',''),'+',''),'.','')";
        private const string CR_LIMPA_CEL =
            "REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(ISNULL(Celular,''),'(',''),')',''),'-',''),' ',''),'+',''),'.','')";
        private const string CR_LIMPA_TEL =
            "REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(ISNULL(Telefone,''),'(',''),')',''),'-',''),' ',''),'+',''),'.','')";

        // Mesma regra do webhook: card não finalizado, ou finalizado mas mexido nas últimas 24h
        private const string CR_ATIVA =
            "CASE WHEN UPPER(ISNULL(Status,'')) NOT IN ('FECHADO','CONCLUIDO','PERDIDO','FINALIZADO','CANCELADO') " +
            "OR DataHoraUltimaGravacao >= DATEADD(HOUR, -24, GETDATE()) THEN 1 ELSE 0 END";

        private const string CR_COLUNAS = @"
    Codigo,
    ISNULL(Descricao, '') AS Descricao,
    ISNULL(NomeCliente, '') AS NomeCliente,
    COALESCE(NULLIF(TelefoneWhatsApp, ''), NULLIF(Celular, ''), '') AS Telefone,
    ISNULL(Status, '') AS Status,
    ISNULL(Funil, '') AS Funil,
    ISNULL(UsuarioCard, '') AS UsuarioCard,
    DataHoraUltimaGravacao";

        /// <summary>
        /// Sugestões enquanto digita: por telefone (todas as variantes, com/sem 55 e com/sem o 9)
        /// ou por nome do contato/cliente. Conversas ativas primeiro.
        /// </summary>
        public async Task<List<ConversaRapidaCard>> BuscarConversasRapidasAsync(string termo, int empresa)
        {
            var lista = new List<ConversaRapidaCard>();
            termo = (termo ?? "").Trim();
            if (termo.Length < 2) return lista;

            var digitos = new string(termo.Where(char.IsDigit).ToArray());
            var ehTelefone = digitos.Length >= 8 && termo.All(ch => char.IsDigit(ch) || " ()+-./".Contains(ch));

            using var conn = new SqlConnection(_connection);
            await conn.OpenAsync();
            using var cmd = new SqlCommand { Connection = conn, CommandTimeout = 10 };
            cmd.Parameters.AddWithValue("@Empresa", empresa);

            string filtro;
            if (ehTelefone && digitos.Length >= 10)
            {
                var variantes = TelefoneBR.GerarVariantes(digitos);
                if (variantes.Count == 0) variantes.Add(digitos);
                var nomes = variantes.Select((_, i) => "@T" + i).ToList();
                for (int i = 0; i < variantes.Count; i++)
                    cmd.Parameters.AddWithValue(nomes[i], variantes[i]);
                var inTel = string.Join(",", nomes);
                filtro = $"({CR_LIMPA_WA} IN ({inTel}) OR {CR_LIMPA_CEL} IN ({inTel}))";
            }
            else if (ehTelefone)
            {
                // Ainda digitando o número: busca por trecho
                cmd.Parameters.AddWithValue("@Trecho", digitos);
                filtro = $"({CR_LIMPA_WA} LIKE '%' + @Trecho + '%' OR {CR_LIMPA_CEL} LIKE '%' + @Trecho + '%')";
            }
            else
            {
                cmd.Parameters.AddWithValue("@Nome", termo);
                filtro = "(Descricao LIKE '%' + @Nome + '%' OR NomeCliente LIKE '%' + @Nome + '%')";
            }

            cmd.CommandText = $@"
SELECT TOP 8 {CR_COLUNAS},
    {CR_ATIVA} AS Ativa
FROM CRMC
WHERE CodEmp = @Empresa
  AND {filtro}
ORDER BY {CR_ATIVA} DESC, Codigo DESC";

            using var rd = await cmd.ExecuteReaderAsync();
            while (await rd.ReadAsync())
                lista.Add(LerConversaRapida(rd));

            return lista;
        }

        /// <summary>
        /// Card ativo deste número (mesma regra do webhook do WhatsApp). Evita abrir um segundo
        /// card para quem já está conversando — a resposta do cliente cairia no outro.
        /// </summary>
        public async Task<ConversaRapidaCard?> BuscarConversaAtivaPorTelefoneAsync(string telefone, int empresa)
        {
            var variantes = TelefoneBR.GerarVariantes(telefone ?? "");
            if (variantes.Count == 0) return null;

            using var conn = new SqlConnection(_connection);
            await conn.OpenAsync();

            var nomes = variantes.Select((_, i) => "@T" + i).ToList();
            var inTel = string.Join(",", nomes);

            using var cmd = new SqlCommand($@"
SELECT TOP 1 {CR_COLUNAS},
    1 AS Ativa
FROM CRMC
WHERE CodEmp = @Empresa
  AND ({CR_LIMPA_WA} IN ({inTel}) OR {CR_LIMPA_CEL} IN ({inTel}))
  AND (
        UPPER(ISNULL(Status,'')) NOT IN ('FECHADO','CONCLUIDO','PERDIDO','FINALIZADO','CANCELADO')
        OR DataHoraUltimaGravacao >= DATEADD(HOUR, -24, GETDATE())
      )
ORDER BY Codigo DESC", conn) { CommandTimeout = 10 };

            cmd.Parameters.AddWithValue("@Empresa", empresa);
            for (int i = 0; i < variantes.Count; i++)
                cmd.Parameters.AddWithValue(nomes[i], variantes[i]);

            using var rd = await cmd.ExecuteReaderAsync();
            return await rd.ReadAsync() ? LerConversaRapida(rd) : null;
        }

        /// <summary>
        /// Funil do lead novo, mesma regra do webhook: número que não existe em nenhum card, ticket
        /// ou cliente entra como "Novo Lead" (RA); quem já é conhecido herda o funil do último card
        /// (menos Fechamento, Pendente Fechamento e Implantação) ou entra em "Contato Feito" (EP).
        /// </summary>
        public async Task<string> DefinirFunilConversaRapidaAsync(string telefone, int empresa)
        {
            var variantes = TelefoneBR.GerarVariantes(telefone ?? "");
            if (variantes.Count == 0) return "RA";

            using var conn = new SqlConnection(_connection);
            await conn.OpenAsync();

            var nomes = variantes.Select((_, i) => "@T" + i).ToList();
            var inTel = string.Join(",", nomes);

            using var cmd = new SqlCommand($@"
SELECT
    (SELECT TOP 1 Funil FROM CRMC
      WHERE CodEmp = @Empresa AND {CR_LIMPA_WA} IN ({inTel})
        AND Funil IS NOT NULL AND Funil <> ''
      ORDER BY Codigo DESC) AS UltimoFunil,
    CASE WHEN
           EXISTS (SELECT 1 FROM CRMC
                   WHERE CodEmp = @Empresa AND ({CR_LIMPA_WA} IN ({inTel}) OR {CR_LIMPA_CEL} IN ({inTel})))
        OR EXISTS (SELECT 1 FROM TicketChamadoC
                   WHERE CodEmp = @Empresa AND {CR_LIMPA_WA} IN ({inTel}))
        OR EXISTS (SELECT 1 FROM Cliente
                   WHERE CodEmp = @Empresa AND ({CR_LIMPA_CEL} IN ({inTel}) OR {CR_LIMPA_TEL} IN ({inTel})))
    THEN 1 ELSE 0 END AS Conhecido", conn) { CommandTimeout = 10 };

            cmd.Parameters.AddWithValue("@Empresa", empresa);
            for (int i = 0; i < variantes.Count; i++)
                cmd.Parameters.AddWithValue(nomes[i], variantes[i]);

            using var rd = await cmd.ExecuteReaderAsync();
            if (!await rd.ReadAsync()) return "RA";

            var conhecido = !rd.IsDBNull(1) && rd.GetInt32(1) == 1;
            if (!conhecido) return "RA";

            var ultimo = rd.IsDBNull(0) ? "" : rd.GetString(0).Trim().ToUpperInvariant();
            return string.IsNullOrWhiteSpace(ultimo) || ultimo is "FC" or "PF" or "IM" ? "EP" : ultimo;
        }

        /// <summary>
        /// Funil sugerido no modal: número que está no cadastro de clientes → "Conversa Cliente" (CC);
        /// senão, a mesma regra do WhatsApp (<see cref="DefinirFunilConversaRapidaAsync"/>).
        /// </summary>
        public async Task<string> SugerirFunilConversaRapidaAsync(string telefone, int empresa)
        {
            var variantes = TelefoneBR.GerarVariantes(telefone ?? "");
            if (variantes.Count == 0) return "RA";

            var nomes = variantes.Select((_, i) => "@T" + i).ToList();
            var inTel = string.Join(",", nomes);

            using (var conn = new SqlConnection(_connection))
            {
                await conn.OpenAsync();
                using var cmd = new SqlCommand($@"
SELECT CASE WHEN EXISTS (
    SELECT 1 FROM Cliente
    WHERE CodEmp = @Empresa AND ({CR_LIMPA_CEL} IN ({inTel}) OR {CR_LIMPA_TEL} IN ({inTel}))
) THEN 1 ELSE 0 END", conn) { CommandTimeout = 10 };

                cmd.Parameters.AddWithValue("@Empresa", empresa);
                for (int i = 0; i < variantes.Count; i++)
                    cmd.Parameters.AddWithValue(nomes[i], variantes[i]);

                if (Convert.ToInt32(await cmd.ExecuteScalarAsync()) == 1)
                    return "CC";
            }

            return await DefinirFunilConversaRapidaAsync(telefone ?? "", empresa);
        }

        private static ConversaRapidaCard LerConversaRapida(SqlDataReader rd) => new(
            Codigo: rd.GetInt32(0),
            Descricao: rd.GetString(1),
            NomeCliente: rd.GetString(2),
            Telefone: rd.GetString(3),
            Status: rd.GetString(4),
            Funil: rd.GetString(5),
            Responsavel: rd.GetString(6),
            UltimaGravacao: rd.IsDBNull(7) ? null : rd.GetDateTime(7),
            Ativa: rd.GetInt32(8) == 1);
    }
}
