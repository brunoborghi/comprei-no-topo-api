# 0004 · Login obrigatório com lista de acesso

Para quem vai criar rota ou liberar alguém. Ao fim, você sabe por que não há modo visitante e o que a API confere a cada chamada.

- **Estado:** em vigor
- **Data:** 2026-12-20. Em 2026-12-31 a lista passou a ser editável pela plataforma
- **Origem:** [estudo da migração](../historico/estudo-dotnet10.md), [segurança](../arquitetura/seguranca.md) e a mudança [recargas-e-configuracao](../../openspec/changes/recargas-e-configuracao/design.md)
- **Par no app:** decisão de mesmo número

## Contexto

O app mostra a carteira real de poucas pessoas. As fontes de mercado e a IA têm cota. Uma conta Google qualquer prova quem a pessoa é, não que ela pode entrar.

## Opções

1. **Modo visitante** com dados de exemplo e mercado aberto. Gasta cota com quem não é usuário e cria um segundo caminho sem titular em cada rota.
2. **Qualquer conta Google.** O login basta, e a cota fica exposta do mesmo jeito.
3. **Login mais lista de acesso no servidor.**

Os documentos não registram a comparação da época. As duas primeiras estão aqui pelo que custariam hoje.

## Decisão

Opção 3. A política padrão da API nega tudo. Uma rota só é pública se estiver classificada assim na [matriz de acesso](../referencia/matriz-de-acesso.md).

## Consequências

- Cada chamada exige token válido, e-mail verificado e presença na lista. Fora da lista a resposta é 403.
- Administração e operações que mudam muito de uma vez conferem de novo a situação da conta no Firebase. Se essa consulta falha, a resposta é 503, não acesso liberado.
- A lista vale em dois lugares: na API e nas regras do banco nomeado. A API grava a cópia que as regras consultam.
- Uma pessoa nova precisa ser incluída por um administrador. Não há cadastro aberto.
- Sonda de saúde e descoberta OAuth continuam públicas, porque são usadas antes do login.

Conferido em 2027-01-02.
