-- Exemplo para SqlCommand no PDV. Parâmetros @emp int, @cpf varchar(14).
SELECT c.Codigo, c.Nome
FROM dbo.Cliente c
JOIN dbo.EvolutClubeAdesao a ON a.CodCliente=c.Codigo AND a.CodEmp=@emp
WHERE a.Ativo='S' AND c.Inativo='N' AND c.TipoCliente='NORMAL'
  -- O bloqueio de crediário só se aplica ao pagamento a prazo.
  AND REPLACE(REPLACE(REPLACE(REPLACE(c.Cpf,'.',''),',',''),'-',''),' ','')=
      REPLACE(REPLACE(REPLACE(@cpf,'.',''),'-',''),' ','');
-- Aplique os preços da empresa somente se retornar exatamente uma linha.