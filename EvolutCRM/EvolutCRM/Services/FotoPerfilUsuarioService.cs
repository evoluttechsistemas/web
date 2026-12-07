using System.Buffers.Binary;
using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;

namespace EvolutCRM.Services;

public sealed class FotoPerfilUsuarioService(
    IConfiguration config, UserState state, ILogger<FotoPerfilUsuarioService> logger)
{
    public const int LimiteBytes = 65536;
    public const int LimiteDimensao = 192;
    private readonly string _connection = config.GetConnectionString("Connection") ?? "";
    private readonly SemaphoreSlim _serializar = new(1, 1);
    private readonly Dictionary<string, string> _fotos = new(StringComparer.OrdinalIgnoreCase);
    private (int Empresa, string Usuario) _sessaoCarregada;

    public event Action? FotosAlteradas;

    public string? Obter(string usuario) =>
        _sessaoCarregada == SessaoAtual() && _fotos.TryGetValue(usuario.Trim(), out var foto) ? foto : null;

    public async Task CarregarAsync()
    {
        var sessao = SessaoAtual();
        if (sessao.Empresa <= 0 || sessao.Usuario.Length == 0 || _sessaoCarregada == sessao)
            return;

        await _serializar.WaitAsync();
        try
        {
            if (_sessaoCarregada == sessao || SessaoAtual() != sessao)
                return;
            const string sql = """
                SELECT LTRIM(RTRIM(u.Usuario)) AS Usuario, p.FotoJpeg
                FROM dbo.UsuarioFotoPerfil p
                INNER JOIN dbo.Usuario u ON u.CodEmp = p.CodEmp AND u.Codigo = p.CodUsuario
                WHERE p.CodEmp = @Empresa AND ISNULL(u.Inativo, 'N') = 'N'
                  AND EXISTS (SELECT 1 FROM dbo.Usuario eu WHERE eu.CodEmp = @Empresa
                    AND UPPER(LTRIM(RTRIM(eu.Usuario))) = @Usuario AND ISNULL(eu.Inativo, 'N') = 'N')
                ORDER BY u.Codigo DESC;
                """;
            using var sqlConnection = new SqlConnection(_connection);
            var banco = await sqlConnection.QueryAsync<FotoUsuario>(sql, new { sessao.Empresa, sessao.Usuario });
            if (SessaoAtual() != sessao)
                return;

            _fotos.Clear();
            foreach (var foto in banco)
                if (EhJpeg(foto.FotoJpeg))
                    _fotos.TryAdd(foto.Usuario, ParaDataUrl(foto.FotoJpeg));
            _sessaoCarregada = sessao;
            FotosAlteradas?.Invoke();
        }
        catch (Exception ex)
        {
            // A foto é opcional. Durante uma publicação sem a tabela, as iniciais continuam disponíveis.
            if (SessaoAtual() == sessao)
            {
                _fotos.Clear();
                _sessaoCarregada = sessao;
                FotosAlteradas?.Invoke();
            }
            if (ex is not SqlException { Number: 208 })
                logger.LogWarning(ex, "Falha ao carregar fotos de perfil da empresa {Empresa}", sessao.Empresa);
        }
        finally
        {
            _serializar.Release();
        }
    }

    public async Task SalvarAsync(byte[] fotoJpeg)
    {
        var sessao = SessaoAtual();
        if (sessao.Empresa <= 0 || sessao.Usuario.Length == 0)
            throw new InvalidOperationException("Sua sessão terminou. Entre novamente para alterar a foto.");
        if (!EhJpeg(fotoJpeg))
            throw new ArgumentException("Não foi possível preparar a foto. Escolha outra imagem.");

        await CarregarAsync();
        await _serializar.WaitAsync();
        try
        {
            if (SessaoAtual() != sessao)
                throw new InvalidOperationException("Sua sessão mudou. Selecione a foto novamente.");

            const string sql = """
                DECLARE @CodUsuario INT;
                SELECT TOP 1 @CodUsuario = Codigo FROM dbo.Usuario
                WHERE CodEmp = @Empresa AND UPPER(LTRIM(RTRIM(Usuario))) = @Usuario
                  AND ISNULL(Inativo, 'N') = 'N'
                ORDER BY Codigo DESC;

                IF @CodUsuario IS NULL
                BEGIN
                    SELECT CAST(0 AS INT);
                    RETURN;
                END;

                UPDATE dbo.UsuarioFotoPerfil WITH (UPDLOCK, HOLDLOCK)
                SET FotoJpeg = @FotoJpeg, AtualizadaEm = GETDATE()
                WHERE CodEmp = @Empresa AND CodUsuario = @CodUsuario;

                IF @@ROWCOUNT = 0
                    INSERT dbo.UsuarioFotoPerfil (CodEmp, CodUsuario, FotoJpeg, AtualizadaEm)
                    VALUES (@Empresa, @CodUsuario, @FotoJpeg, GETDATE());

                SELECT CAST(1 AS INT);
                """;
            using var sqlConnection = new SqlConnection(_connection);
            await sqlConnection.OpenAsync();
            using var transacao = sqlConnection.BeginTransaction(IsolationLevel.ReadCommitted);
            var resultado = await sqlConnection.ExecuteScalarAsync<int>(sql,
                new { sessao.Empresa, sessao.Usuario, FotoJpeg = fotoJpeg }, transacao);
            if (resultado != 1 || SessaoAtual() != sessao)
                throw new InvalidOperationException("A conta atual não está disponível para alterar a foto.");
            transacao.Commit();

            if (_sessaoCarregada != sessao)
                _fotos.Clear();
            _sessaoCarregada = sessao;
            _fotos[sessao.Usuario] = ParaDataUrl(fotoJpeg);
            FotosAlteradas?.Invoke();
        }
        catch (SqlException ex) when (ex.Number == 208)
        {
            throw new InvalidOperationException("A foto de perfil está aguardando a atualização do banco do CRM.");
        }
        finally
        {
            _serializar.Release();
        }
    }

    private (int Empresa, string Usuario) SessaoAtual() =>
        state.IsReady ? (state.CurrentCompanyId, state.CurrentUser.Trim().ToUpperInvariant()) : (0, "");

    private static string ParaDataUrl(byte[] foto) => "data:image/jpeg;base64," + Convert.ToBase64String(foto);

    private static bool EhJpeg(byte[]? foto)
    {
        if (foto is not { Length: >= 4 and <= LimiteBytes } ||
            foto[0] != 0xff || foto[1] != 0xd8 || foto[^2] != 0xff || foto[^1] != 0xd9)
            return false;

        var posicao = 2;
        var temDimensoes = false;
        while (posicao + 4 <= foto.Length && foto[posicao++] == 0xff)
        {
            while (posicao < foto.Length - 3 && foto[posicao] == 0xff)
                posicao++;
            var marcador = foto[posicao++];
            var tamanho = BinaryPrimitives.ReadUInt16BigEndian(foto.AsSpan(posicao, 2));
            if (tamanho < 2 || posicao + tamanho > foto.Length - 2)
                return false;
            if (marcador == 0xda)
                return temDimensoes;

            if (marcador is >= 0xc0 and <= 0xcf and not (0xc4 or 0xc8 or 0xcc))
            {
                if (temDimensoes || tamanho < 8)
                    return false;
                var altura = BinaryPrimitives.ReadUInt16BigEndian(foto.AsSpan(posicao + 3, 2));
                var largura = BinaryPrimitives.ReadUInt16BigEndian(foto.AsSpan(posicao + 5, 2));
                if (altura is 0 or > LimiteDimensao || largura is 0 or > LimiteDimensao)
                    return false;
                temDimensoes = true;
            }
            posicao += tamanho;
        }
        return false;
    }

    private sealed class FotoUsuario
    {
        public string Usuario { get; set; } = "";
        public byte[] FotoJpeg { get; set; } = [];
    }
}
