sealed partial class Ponto {
    internal string Etapa {get;private set;}="validação da sessão";
    internal static string Diagnostico(string etapa,int? sql,int? sistema){
        var codigo=sql.HasValue?$" SQL {sql}.":"";
        var os=sistema.HasValue?$" Windows {sistema}.":"";
        var detalhe=sql switch{
            5120=>"O SQL Server não conseguiu abrir um arquivo físico do banco."+os+" Confira o log do SQL Server na instância indicada.",
            18456=>"Confira a credencial SQL configurada.",
            4060=>"Confira o banco configurado e o acesso do login SQL.",
            229 or 262=>"Confira as permissões SQL para esta operação.",
            -2 or 258=>"Tempo esgotado. Confira o servidor e a conexão.",
            _=>"Não foi possível confirmar a operação."
        };
        return $"Falha na etapa de {etapa}.{codigo} {detalhe}";
    }
    internal static int? CodigoWindows(string mensagem){
        var m=System.Text.RegularExpressions.Regex.Match(mensagem,@"(?i)(?:operating system error|erro (?:do |de )?sistema operacional)\D{0,16}(\d{1,9})");
        return int.TryParse(m.Groups[1].Value,out int codigo)?codigo:null;
    }
}
