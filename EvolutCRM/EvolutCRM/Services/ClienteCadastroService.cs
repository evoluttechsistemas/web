using EvolutCRM.Models;
using Microsoft.Data.SqlClient;
using System.Data;

namespace EvolutCRM.Services;

public class ClienteCadastroService
{
    private readonly string _conn;
    private readonly UserState _state;

    public ClienteCadastroService(IConfiguration cfg, UserState state)
    {
        _conn = cfg.GetConnectionString("Connection") ?? "";
        _state = state;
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

    private string UsuarioAtual =>
        string.IsNullOrWhiteSpace(_state.CurrentUser)
            ? "SISTEMA"
            : _state.CurrentUser.Trim().ToUpper();

    private static string Limitar(string? valor, int tamanho)
    {
        var texto = (valor ?? "").Trim();
        return texto.Length > tamanho ? texto[..tamanho] : texto;
    }

    // Mantém a empresa da sessão como limite de todas as pesquisas.
    public async Task<(List<ClienteCadastroModel> Itens, int Total)> BuscarAsync(
        string termo, string situacao, int pagina, int tamanho, CancellationToken ct)
    {
        var itens = new List<ClienteCadastroModel>();
        int total = 0;
        string texto = string.Join(" ", (termo ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (texto.Length > 150) texto = texto[..150];
        string digitos = texto.All(c => char.IsAsciiDigit(c) || ".-,/ ()+".Contains(c))
            ? new string(texto.Where(char.IsAsciiDigit).ToArray()) : "";
        int codigo = int.TryParse(texto.TrimStart('#'), out int numero) && numero > 0 ? numero : -1;
        int inicio = (Math.Max(1, pagina) - 1) * tamanho;
        await using var conn = new SqlConnection(_conn);
        await conn.OpenAsync(ct);
        const string sql = """
            ;WITH Base AS (
                SELECT Codigo,CodEmp,Nome,Apelido,Cpf,Celular,Telefone,Email,NomeCidade,UF,
                    ISNULL(Inativo,'N') AS Inativo,
                    COALESCE(NULLIF(LTRIM(RTRIM(Apelido)),''),Nome,'') AS Exibicao,
                    REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(Cpf,'.',''),',',''),'-',''),'/',''),' ','') AS Documento,
                    REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(Celular,' ',''),'-',''),'(',''),')',''),'+',''),'.','') AS Movel,
                    REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(Telefone,' ',''),'-',''),'(',''),')',''),'+',''),'.','') AS Fixo
                FROM dbo.Cliente
                WHERE CodEmp=@empresa AND (@situacao='T' OR ISNULL(Inativo,'N')=@situacao)
            ), Ordenado AS (
                SELECT *, COUNT(*) OVER() AS Total,
                    ROW_NUMBER() OVER(ORDER BY
                        CASE WHEN @texto='' THEN 5
                             WHEN Codigo=@codigo THEN 0
                             WHEN @digitos<>'' AND Documento=@digitos THEN 1
                             WHEN @digitos<>'' AND (Movel=@digitos OR Fixo=@digitos) THEN 2
                             WHEN Nome COLLATE Latin1_General_CI_AI=@texto OR Apelido COLLATE Latin1_General_CI_AI=@texto THEN 3
                             WHEN CHARINDEX(@texto,Nome COLLATE Latin1_General_CI_AI)=1
                               OR CHARINDEX(@texto,Apelido COLLATE Latin1_General_CI_AI)=1 THEN 4
                             ELSE 5 END, Inativo,Exibicao,Codigo) AS Posicao
                FROM Base
                WHERE @texto='' OR Codigo=@codigo
                   OR CHARINDEX(@texto,Nome COLLATE Latin1_General_CI_AI)>0
                   OR CHARINDEX(@texto,Apelido COLLATE Latin1_General_CI_AI)>0
                   OR CHARINDEX(@texto,Email COLLATE Latin1_General_CI_AI)>0
                   OR CHARINDEX(@texto,NomeCidade COLLATE Latin1_General_CI_AI)>0
                   OR CHARINDEX(@texto,Cpf)>0
                   OR (@digitos<>'' AND (CHARINDEX(@digitos,Documento)>0
                       OR CHARINDEX(@digitos,Movel)>0 OR CHARINDEX(@digitos,Fixo)>0))
            )
            SELECT Codigo,CodEmp,Nome,Apelido,Cpf,Celular,Telefone,Email,NomeCidade,UF,Inativo,Total
            FROM Ordenado WHERE Posicao>@inicio AND Posicao<=@fim ORDER BY Posicao
            """;
        await using var cmd = new SqlCommand(sql,conn);
        cmd.Parameters.Add("@empresa",SqlDbType.Int).Value = CodEmpAtual;
        cmd.Parameters.Add("@texto",SqlDbType.NVarChar,150).Value = texto;
        cmd.Parameters.Add("@digitos",SqlDbType.VarChar,150).Value = digitos;
        cmd.Parameters.Add("@codigo",SqlDbType.Int).Value = codigo;
        cmd.Parameters.Add("@situacao",SqlDbType.Char,1).Value = situacao is "S" or "T" ? situacao : "N";
        cmd.Parameters.Add("@inicio",SqlDbType.Int).Value = inicio;
        cmd.Parameters.Add("@fim",SqlDbType.Int).Value = inicio+tamanho;
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct))
        {
            total = Convert.ToInt32(rd["Total"]);
            itens.Add(new ClienteCadastroModel
            {
                Codigo = Convert.ToInt32(rd["Codigo"]), CodEmp = Convert.ToInt32(rd["CodEmp"]),
                Nome = Convert.ToString(rd["Nome"]) ?? "", Apelido = Convert.ToString(rd["Apelido"]) ?? "",
                CpfCnpj = Convert.ToString(rd["Cpf"]) ?? "", Telefone = Convert.ToString(rd["Telefone"]) ?? "",
                Celular = Convert.ToString(rd["Celular"]) ?? "", Email = Convert.ToString(rd["Email"]),
                NomeCidade = Convert.ToString(rd["NomeCidade"]) ?? "", UF = Convert.ToString(rd["UF"]) ?? "",
                Inativo = string.Equals(Convert.ToString(rd["Inativo"]),"S",StringComparison.OrdinalIgnoreCase)
            });
        }
        return (itens,total);
    }


    public async Task<ClienteCadastroModel?> ObterAsync(int codigo)
    {
        await using var conn = new SqlConnection(_conn);
        await conn.OpenAsync();

        await using var cmd = new SqlCommand(@"
SELECT TOP 1
    Codigo,
    CodEmp,
    ISNULL(Nome, '') AS Nome,
    ISNULL(Apelido, '') AS Apelido,
    ISNULL(Cpf, '') AS Cpf,
    ISNULL(Endereco, '') AS Endereco,
    ISNULL(NumeroEndereco, '') AS NumeroEndereco,
    ISNULL(Bairro, '') AS Bairro,
    ISNULL(NomeCidade, '') AS NomeCidade,
    ISNULL(UF, '') AS UF,
    ISNULL(CEP, '') AS CEP,
    ISNULL(ComplementoEndereco, '') AS ComplementoEndereco,
    ISNULL(Telefone, '') AS Telefone,
    ISNULL(Celular, '') AS Celular,
    ISNULL(Email, '') AS Email,
    ISNULL(Observacao, '') AS Observacao,
    ISNULL(Inativo, 'N') AS Inativo
FROM Cliente
WHERE Codigo = @Codigo
  AND CodEmp = @CodEmp", conn);

        cmd.Parameters.AddWithValue("@Codigo", codigo);
        cmd.Parameters.AddWithValue("@CodEmp", CodEmpAtual);

        await using var rd = await cmd.ExecuteReaderAsync();
        if (!await rd.ReadAsync()) return null;
        var cliente = Mapear(rd);
        await rd.CloseAsync();
        await using var clube = new SqlCommand(@"
IF OBJECT_ID('dbo.EvolutClubeLoja','U') IS NOT NULL
    SELECT LinkClube,Ativo,EmpresaLoja
    FROM dbo.EvolutClubeLoja WHERE CodEmp=@emp AND CodCliente=@id", conn);
        clube.Parameters.Add("@emp",SqlDbType.Int).Value = cliente.CodEmp;
        clube.Parameters.Add("@id",SqlDbType.Int).Value = cliente.Codigo;
        await using var dados = await clube.ExecuteReaderAsync();
        if (await dados.ReadAsync())
        {
            cliente.LinkClube = dados.GetString(0);
            cliente.ClubeAtivo = dados.GetBoolean(1);
            cliente.EmpresaLoja = dados.GetInt32(2);
        }
        return cliente;
    }

    public async Task<int> SalvarAsync(ClienteCadastroModel cliente)
    {
        if (cliente.Codigo > 0)
        {
            await AtualizarAsync(cliente);
            return cliente.Codigo;
        }

        await using var conn = new SqlConnection(_conn);
        await conn.OpenAsync();

        await using var cmd = new SqlCommand(@"
DECLARE @NovoCliente TABLE (Codigo INT);

INSERT INTO Cliente
(
    CodEmp,
    Cpf, Nome, Apelido,
    Endereco, NumeroEndereco, Bairro, NomeCidade, UF, CEP, ComplementoEndereco,
    Telefone, Celular, Email, Observacao,
    TipoCliente, ContribuinteICMS, Inativo,
    DataHoraUltimaGravacao, UsuarioUltimaGravacao,
    FisicaJuridica, ClienteMensalista,
    BloqueiaVendaCrediario, EnviaForcaVendas, AcrescimoCRD, EmiteBoleto
)
OUTPUT INSERTED.Codigo INTO @NovoCliente
VALUES
(
    @CodEmp,
    @Cpf, @Nome, @Apelido,
    @Endereco, @NumeroEndereco, @Bairro, @NomeCidade, @UF, @CEP, @ComplementoEndereco,
    @Telefone, @Celular, @Email, @Observacao,
    'NORMAL', 'N', @Inativo,
    GETDATE(), @Usuario,
    @FisicaJuridica, 'N',
    'N', 'N', 'N', 'N'
);

SELECT Codigo FROM @NovoCliente;", conn);

        PreencherParametros(cmd, cliente);

        return await GravarClienteEClubeAsync(cmd, cliente);
    }

    public async Task AtualizarAsync(ClienteCadastroModel cliente)
    {
        await using var conn = new SqlConnection(_conn);
        await conn.OpenAsync();

        await using var cmd = new SqlCommand(@"
UPDATE Cliente
SET
    Cpf = @Cpf,
    Nome = @Nome,
    Apelido = @Apelido,
    Endereco = @Endereco,
    NumeroEndereco = @NumeroEndereco,
    Bairro = @Bairro,
    NomeCidade = @NomeCidade,
    UF = @UF,
    CEP = @CEP,
    ComplementoEndereco = @ComplementoEndereco,
    Telefone = @Telefone,
    Celular = @Celular,
    Email = @Email,
    Observacao = @Observacao,
    Inativo = @Inativo,
    FisicaJuridica = @FisicaJuridica,
    DataHoraUltimaGravacao = GETDATE(),
    UsuarioUltimaGravacao = @Usuario
WHERE Codigo = @Codigo
  AND CodEmp = @CodEmp", conn);

        cmd.Parameters.AddWithValue("@Codigo", cliente.Codigo);
        PreencherParametros(cmd, cliente);

        await GravarClienteEClubeAsync(cmd, cliente);
    }

    private static async Task<int> GravarClienteEClubeAsync(SqlCommand cmd, ClienteCadastroModel cliente)
    {
        var link = cliente.LinkClube.Trim().ToLowerInvariant();
        var ativo = cliente.ClubeAtivo;
        if (ativo || link.Length > 0)
        {
            if (link is "demo" or "api" ||
                !System.Text.RegularExpressions.Regex.IsMatch(link, @"\A[a-z0-9][a-z0-9-]{0,59}\z"))
                throw new InvalidOperationException("Informe um endereço válido para o EvolutClube, como mercadosaojose.");
            if (ativo && cliente.CpfCnpj.Count(char.IsAsciiDigit) != 14)
                throw new InvalidOperationException("O EvolutClube precisa do CNPJ do mercado com 14 dígitos.");
            if (cliente.EmpresaLoja is not > 0)
                throw new InvalidOperationException("Informe o código da empresa no banco do mercado.");
        }

        await using var transacao = (SqlTransaction)await cmd.Connection!.BeginTransactionAsync();
        cmd.Transaction = transacao;
        int codigo = cliente.Codigo;
        if (codigo == 0)
            codigo = Convert.ToInt32(await cmd.ExecuteScalarAsync());
        else
        {
            cmd.CommandText += "; SELECT @@ROWCOUNT;";
            if (Convert.ToInt32(await cmd.ExecuteScalarAsync()) != 1)
                throw new InvalidOperationException("Cliente não encontrado nesta empresa.");
        }

        await using var clube = new SqlCommand(@"
IF OBJECT_ID('dbo.EvolutClubeLoja','U') IS NULL
BEGIN
    IF @link<>'' RAISERROR('Instale o script EvolutClubeLoja no banco do Help.',16,1);
    RETURN;
END;
IF @link=''
    UPDATE dbo.EvolutClubeLoja SET Ativo=0 WHERE CodEmp=@emp AND CodCliente=@id AND Ativo=1;
ELSE
BEGIN
    UPDATE dbo.EvolutClubeLoja WITH (UPDLOCK,HOLDLOCK)
    SET LinkClube=@link,Ativo=@ativo,EmpresaLoja=@empresa
    WHERE CodEmp=@emp AND CodCliente=@id;
    IF @@ROWCOUNT=0
        INSERT dbo.EvolutClubeLoja(CodEmp,CodCliente,LinkClube,Ativo,EmpresaLoja)
        VALUES(@emp,@id,@link,@ativo,@empresa);
END;",cmd.Connection,transacao);
        clube.Parameters.Add("@emp",SqlDbType.Int).Value = cmd.Parameters["@CodEmp"].Value;
        clube.Parameters.Add("@id",SqlDbType.Int).Value = codigo;
        clube.Parameters.Add("@link",SqlDbType.VarChar,60).Value = link;
        clube.Parameters.Add("@ativo",SqlDbType.Bit).Value = ativo;
        clube.Parameters.Add("@empresa",SqlDbType.Int).Value = cliente.EmpresaLoja ?? 0;
        try { await clube.ExecuteNonQueryAsync(); }
        catch (SqlException ex) when (ex.Number is 2601 or 2627)
        {
            throw new InvalidOperationException("Este endereço do EvolutClube já pertence a outro cliente.",ex);
        }
        await transacao.CommitAsync();
        return codigo;
    }

    public async Task ExcluirAsync(int codigo)
    {
        await using var conn = new SqlConnection(_conn);
        await conn.OpenAsync();

        await using var cmd = new SqlCommand(@"
UPDATE Cliente
SET
    Inativo = 'S',
    DataHoraUltimaGravacao = GETDATE(),
    UsuarioUltimaGravacao = @Usuario
WHERE Codigo = @Codigo
  AND CodEmp = @CodEmp", conn);

        cmd.Parameters.AddWithValue("@Codigo", codigo);
        cmd.Parameters.AddWithValue("@CodEmp", CodEmpAtual);
        cmd.Parameters.AddWithValue("@Usuario", UsuarioAtual);

        await cmd.ExecuteNonQueryAsync();
    }

    private void PreencherParametros(SqlCommand cmd, ClienteCadastroModel cliente)
    {
        cmd.Parameters.AddWithValue("@CodEmp", CodEmpAtual);
        cmd.Parameters.AddWithValue("@Cpf", Limitar(cliente.CpfCnpj, 20));
        cmd.Parameters.AddWithValue("@Nome", Limitar(cliente.Nome, 150));
        cmd.Parameters.AddWithValue("@Apelido", Limitar(cliente.Apelido, 80));
        cmd.Parameters.AddWithValue("@Endereco", Limitar(cliente.Endereco, 150));
        cmd.Parameters.AddWithValue("@NumeroEndereco", Limitar(cliente.NumeroEndereco, 20));
        cmd.Parameters.AddWithValue("@Bairro", Limitar(cliente.Bairro, 80));
        cmd.Parameters.AddWithValue("@NomeCidade", Limitar(cliente.NomeCidade, 80));
        cmd.Parameters.AddWithValue("@UF", Limitar(cliente.UF, 2).ToUpperInvariant());
        cmd.Parameters.AddWithValue("@CEP", Limitar(cliente.CEP, 10));
        cmd.Parameters.AddWithValue("@ComplementoEndereco", Limitar(cliente.ComplementoEndereco, 120));
        cmd.Parameters.AddWithValue("@Telefone", Limitar(cliente.Telefone, 30));
        cmd.Parameters.AddWithValue("@Celular", Limitar(cliente.Celular, 30));
        cmd.Parameters.AddWithValue("@Email", Limitar(cliente.Email, 120));
        cmd.Parameters.AddWithValue("@Observacao", Limitar(cliente.Observacao, 500));
        cmd.Parameters.AddWithValue("@Inativo", cliente.Inativo ? "S" : "N");
        cmd.Parameters.AddWithValue("@FisicaJuridica", cliente.FisicaJuridica);
        cmd.Parameters.AddWithValue("@Usuario", UsuarioAtual);
    }

    private static ClienteCadastroModel Mapear(SqlDataReader rd)
    {
        return new ClienteCadastroModel
        {
            Codigo = Convert.ToInt32(rd["Codigo"]),
            CodEmp = Convert.ToInt32(rd["CodEmp"]),
            Nome = rd["Nome"]?.ToString() ?? "",
            Apelido = rd["Apelido"]?.ToString() ?? "",
            CpfCnpj = rd["Cpf"]?.ToString() ?? "",
            Endereco = rd["Endereco"]?.ToString() ?? "",
            NumeroEndereco = rd["NumeroEndereco"]?.ToString() ?? "",
            Bairro = rd["Bairro"]?.ToString() ?? "",
            NomeCidade = rd["NomeCidade"]?.ToString() ?? "",
            UF = rd["UF"]?.ToString() ?? "",
            CEP = rd["CEP"]?.ToString() ?? "",
            ComplementoEndereco = rd["ComplementoEndereco"]?.ToString() ?? "",
            Telefone = rd["Telefone"]?.ToString() ?? "",
            Celular = rd["Celular"]?.ToString() ?? "",
            Email = rd["Email"]?.ToString() ?? "",
            Observacao = rd["Observacao"]?.ToString() ?? "",
            Inativo = string.Equals(rd["Inativo"]?.ToString(), "S", StringComparison.OrdinalIgnoreCase)
        };
    }
}
