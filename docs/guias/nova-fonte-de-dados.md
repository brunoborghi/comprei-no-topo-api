# Ligar uma fonte de dados

Para quem vai buscar dados num site ou serviço que a API ainda não usa. Ao fim, a fonte tem limite, teste sem rede, lugar na ordem de consulta e um jeito de ser desligada.

O que cada fonte atual entrega está em [Fontes de mercado](../arquitetura/fontes-de-mercado.md).

## Pré-requisitos

- Autorização de uso conferida: os termos do site permitem a leitura automática, e a cota serve. Registre isso na mudança do OpenSpec.
- Uma decisão escrita sobre o que a fonte entrega e quem ela substitui ou confere.
- Se há chave, ela existe no Secret Manager, e a conta que executa a API pode lê-la. Ver [Publicar no Cloud Run](deploy.md).

## Passos

1. **Grave respostas reais** da fonte, com ativos de exemplo e sem chave no texto, em `tests/CompreiNoTopo.Tests/Fixtures/<fonte>/`. Grave também uma resposta de erro e uma vazia.

2. **Escreva os testes** sobre esses arquivos, com transporte simulado. Cubra o dado certo, a unidade e a moeda, o campo ausente, a resposta com formato inesperado, `429`, tempo esgotado e fonte fora do ar.

3. **Registre o cliente HTTP** em `ServiceCollectionExtensions.cs`, com identificação neutra, limite de tamanho e a política comum:

   ```csharp
   services.AddHttpClient("ExemploUpstream", client =>
   {
       client.DefaultRequestHeaders.UserAgent.ParseAdd("CompreiNoTopo/1.0");
       client.MaxResponseContentBufferSize = 8_000_000;
   }).AddUpstreamResilience(8);
   ```

   O número é o prazo total em segundos. A política repete uma vez, só em leitura. O verificador de arquitetura recusa um cliente sem ela. Se a rotina agendada também usa o cliente, acrescente o nome à lista que recebe `JobProviderHandler`, que limita as chamadas por reserva.

4. **Escreva o adaptador** em `src/CompreiNoTopo.Infrastructure/Market/`, atrás de uma porta de Application. Ele:

   - manda ao site só o código do ativo, nunca titular, quantidade ou saldo;
   - leva a chave em cabeçalho, nunca na URL nem no log;
   - separa "a fonte disse que não há" de "a fonte não respondeu";
   - guarda no cache com `Store`, que exige tamanho, e prazo explícito;
   - não troca um valor bom guardado por uma resposta vazia ou parcial.

5. **Dê um lugar a ela na ordem.** Para preço, proventos, eventos, catálogo ou perfil da B3, a ordem fica em [`MarketSourcePolicy`](../../src/CompreiNoTopo.Application/UseCases/Market/MarketSourcePolicy.cs). Não escreva a ordem no adaptador.

6. **Decida onde a leitura acontece.** Dado que muda pouco ou custa caro entra numa rotina e fica guardado; as consultas leem o que está guardado. Ver [Rotinas](../arquitetura/rotinas.md). Uma tarefa nova precisa de identidade e rota próprias.

7. **Crie a forma de desligar.** Acrescente o nome à lista de `market.disabledAdapters` em `SettingsCatalog.cs` e a `ADAPTERS` em `tools/deploy/cloud_run.py`. As duas listas precisam ser iguais. Com a fonte desligada, a API não a consulta e diz o motivo.

8. **Se ela vai trocar outra fonte,** rode as duas lado a lado e compare antes de mudar a ordem. Foi assim em [brapi-fonte-principal](../../openspec/changes/brapi-fonte-principal/design.md).

9. **Atualize a documentação:** [Fontes de mercado](../arquitetura/fontes-de-mercado.md) e, se houver variável nova, [Variáveis e segredos](../referencia/variaveis-e-segredos.md).

## Como conferir

- `node tools/architecture/check.cjs` e os testes de unidade passam sem rede.
- Com a fonte desligada, a rota responde com o motivo, e não com valor antigo sem aviso.
- Com a fonte fora do ar no teste, o valor guardado continua lá, com a data dele.
- Depois de publicar: o consumo e a origem aparecem em `GET /api/v1/admin/system/status` quando a fonte tem cota.
- Se uma rotina usa a fonte, o [executor](rotinas.md#executor) também foi publicado.

Conferido em 2027-01-02.
