# Design: Organizar telas (API)

Ler antes: `proposal.md` desta pasta; `design.md` (D1, D3 e D6) e `api.md` da mudança de mesmo nome em `comprei-no-topo-app`; `docs/E02.md` (publicação das regras); em `tools/firestore/named.rules`, `isValidUserProfile`, `isValidJourney`, `isValidMagic` e a regra `match /users/{userId}`.

Linhas conferidas em `origin/main` `04093c0`, de 31/12/2026: conferir antes de usar.

## Regras gerais

1. **Limite de expressões.** Um pedido avalia no máximo 1000 expressões e as regras não têm laço. Toda verificação nova tem custo fixo. O campo só é validado quando muda, como `journey`.
2. **Testes antes da regra.** Cada linha de D2 tem teste em `rules.test.cjs` antes de a regra ser escrita.
3. **Só acréscimo.** Nenhuma verificação existente é afrouxada. Perfil que era válido continua válido; perfil que era inválido continua inválido.

## Onda 0 · Regras (sozinha)

### D1 Formato aceito

O app grava (D6 do app):

```json
{
  "layout": {
    "v": 1,
    "phone": { "visao-geral--business": { "o": ["monthly-income"], "h": ["health"] } },
    "large": { "risco.risk": { "o": ["grade"], "h": [], "s": { "grade": "half" }, "a": [] } },
    "nav":   { "order": ["visao-geral", "proventos"], "bar": ["visao-geral", "ativos", "proventos", "mercado"] }
  }
}
```

A escrita é por caminho de campo (`layout.large.<chave>`, junto com `layout.v` e `updatedAt`), com `updateDoc`. Chaves de superfície usam `a-z`, `0-9`, `-` e `.`; por isso o app usa `FieldPath`, não texto com pontos.

### D2 Validação

Função nova `isValidLayout(layout)` em `named.rules`, ao lado de `isValidJourney`:

| # | Verificação | Forma nas regras |
|---|---|---|
| 1 | `layout` é mapa | `layout is map` |
| 2 | Só as chaves conhecidas | `layout.keys().hasOnly(['v', 'phone', 'large', 'nav'])` |
| 3 | Versão presente e inteira | `layout.v is int && layout.v >= 1 && layout.v <= 99` |
| 4 | `phone` e `large`, quando presentes, são mapas de até 64 chaves | `isValidLayoutForm(layout.get('phone', {}))`, idem `large` |
| 5 | Chaves de superfície no formato do app, com até 48 caracteres cada em média | `(form.size() == 0 \|\| form.keys() == form.keys().join(',').split(',')) && form.keys().join(',').size() <= 3135 && form.keys().join(',').matches('^[a-z0-9.,-]*$')` (64 × 48 + 63 vírgulas) |
| 6 | `nav`, quando presente, é mapa só com `order` e `bar` | `nav.keys().hasOnly(['order', 'bar'])` |
| 7 | `nav.order`, quando presente, é lista de até 16 textos | `isValidNavList(nav.get('order', []), 16)` |
| 8 | `nav.bar`, quando presente, é lista de exatamente 4 textos | `isValidNavList(nav.bar, 4) && nav.bar.size() == 4` |

`isValidNavList(list, max)` usa o mesmo recurso de `isValidMagic`: `list is list && list.size() <= max && (list.size() == 0 || list == list.join(',').split(',')) && list.join(',').matches('^[a-z0-9,-]*$') && list.join(',').size() <= max * 33`. A igualdade com o próprio `split` garante que todo item é texto.

Ajuste da execução (01/01/2027): a igualdade com o `split` também entrou na linha 5. Sem ela, uma chave com vírgula (`risco,risk`) passaria pelo formato, porque a vírgula é o separador da junção, e o delta da spec só admite letras minúsculas, dígitos, hífen e ponto. As linhas 6 a 8 ficaram em `isValidLayoutNav`. Um texto vazio em `nav` é aceito: o app o trata como item desconhecido.

As regras **não** validam o interior de cada superfície (`o`, `h`, `s`, `a`): não há laço, e o conjunto de chaves alteradas de um mapa de chaves livres não pode ser indexado. O risco e o tratamento estão em `proposal.md`.

As regras também **não** impõem regra de produto (por exemplo, "Início" em primeiro na barra): isso é do app.

### D3 Encaixe no perfil

Em `isValidUserProfile`:

- incluir `'layout'` na lista do `hasOnly`;
- acrescentar `&& (!('layout' in data) || data.layout == existing().get('layout', null) || isValidLayout(data.layout))`.

Em `match /users/{userId}`:

- `create`: incluir `'layout'` no `hasAny` que barra campos na criação;
- `update`: incluir `'layout'` em `affectedKeys().hasOnly([...])`.

Ajuste da execução (01/01/2027), pelo limite de expressões: trocar 12 degraus no maior perfil, por quem entra pela lista da plataforma, ficou acima de 1000 só com a verificação condicional, que custa cerca de 7 unidades mesmo sem `layout` mudar. A validação de `layout` não foi reduzida. Saíram de `isValidUserProfile` quatro testes de tipo que a comparação seguinte já garante: `ownerId is string` (igual ao `uid`), `theme is string` e `density is string` (`in` de lista de textos) e `textScale is number` (`in` de lista de números). Outro tipo continua recusado, com teste em criação e atualização.

Folga medida no emulador 1.23.0, no maior perfil, em quantidade de `&& true` que ainda cabe na regra:

| Gravação | Acesso | Antes da mudança | Só com D3 | Depois |
|---|---|---|---|---|
| 12 degraus | lista do deploy | 12 | 5 | 13 |
| 12 degraus | lista da plataforma | 3 | estoura | 5 |
| Fechar um mês com poda | lista do deploy | 48 | 42 | 50 |
| Fechar um mês com poda | lista da plataforma | 40 | 33 | 41 |
| Trocar uma superfície | as duas | não existia | 64 ou mais | 64 ou mais |

Consequência: a próxima condição no perfil precisa de nova medição. Trocar 12 degraus e `layout` na mesma gravação não cabe no limite; o app grava cada um separado.

Remover o campo inteiro (`deleteField()` em `layout`) é aceito: é o "Restaurar tudo" do app.

`get`, `list` e `delete` não mudam.

### D4 Testes

Teste novo em `rules.test.cjs`, "organização das telas: o titular grava só `layout` na forma aceita", no ambiente `named`:

| Caso | Esperado |
|---|---|
| Perfil sem `layout` lê e atualiza `theme` | aceito (não regrediu) |
| Criação do perfil já com `layout` | recusado |
| `layout` completo de D1 por `updateDoc` | aceito |
| Uma superfície por `FieldPath('layout','large','risco.risk')` com `layout.v` | aceito |
| `layout` sem `v`; `v` texto; `v` 0; `v` 100 | recusado |
| Chave estranha em `layout` (`tablet`) | recusado |
| `phone` com 64 chaves / com 65 | aceito / recusado |
| Chave de superfície com maiúscula, espaço ou `/` | recusado |
| `large` como lista ou texto | recusado |
| `nav` com chave estranha | recusado |
| `nav.bar` com 3 e com 5 itens; com um número entre os itens | recusado |
| `nav.order` com 16 / com 17 itens | aceito / recusado |
| `deleteField()` em `layout` | aceito |
| Gravar `layout` junto com `displayName` | recusado |
| Outro titular, conta fora da lista, e-mail não verificado e visitante leem ou gravam `layout` de A | recusado |
| `layout` já gravado e inválido pelas regras novas (semeado com as regras desligadas) não impede atualizar `theme` | aceito (só valida quando muda) |

Limite de expressões: acrescentar ao maior perfil dos testes "Travessia: degraus, fechamentos e preferências não se alteram entre si" e "a lista da plataforma cheia não passa do limite de expressões na maior gravação do perfil" um `layout` com `phone` e `large` de 64 chaves de 48 caracteres, `nav.order` de 16 e `nav.bar` de 4, e uma gravação que troca uma superfície. As duas continuam aceitas.

### D5 Publicação

Pelo procedimento de `docs/E02.md`, só com o pedido do titular:

1. Guardar a referência da release ativa do banco nomeado.
2. Em contexto protegido, com `ALLOWED_EMAILS` injetada: `node tools/firestore/render.cjs`.
3. Comparar `named.rendered.rules` com a release ativa: a diferença é só a desta mudança.
4. Publicar no banco nomeado `ai-studio-compreinotopo-d38a7977-39d6-49f9-a2bb-429b57ab36c8`.
5. Conferir com uma conta liberada: atualizar `theme` (não regrediu) e gravar e apagar um `layout` mínimo (`{v: 1}`).

Não há deploy do Cloud Run nesta mudança.

## Retorno

Publicar de novo a release anterior. Perfis que já tenham `layout` passam a ser recusados em **qualquer** atualização, por causa do `hasOnly`. Por isso o retorno só é seguro antes de o app da Onda 0 ir para produção; depois disso, o retorno é manter `layout` aceito e desligar o recurso no app.

## Validação

- `node --test tools/firestore/rules.test.cjs` com o emulador (`tools/verify-integration.ps1`), 100% verde, sem alterar expectativa existente.
- Aceite comum da API, embora nenhum código .NET mude: `dotnet format CompreiNoTopo.sln --verify-no-changes --no-restore`, `node tools/architecture/check.cjs`, build Release sem avisos e testes unitários verdes.
- `openspec validate organizar-telas --strict`.
