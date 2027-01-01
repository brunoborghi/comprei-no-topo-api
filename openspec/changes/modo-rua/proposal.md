# Proposta: Modo rua (API)

O portão, a tela de bloqueio, a leitura do Wi-Fi e a biometria estão na mudança de mesmo nome em `comprei-no-topo-app`. Esta parte cobre as regras do banco, o texto do push e a resposta da rota do widget.

## Por quê

O modo rua faz o app abrir sem verificação extra só em uma rede Wi-Fi que o responsável cadastrou; fora dela, pede a biometria do aparelho. O responsável decidiu, em 01/01/2027, que a chave e a lista de redes ficam na conta, para valer em todos os aparelhos.

Três coisas dependem da API:

- O app precisa de um lugar no banco nomeado para a chave e as redes, e as regras de hoje negam qualquer coleção nova.
- O push mostra ticker, preço-alvo e provento por ação na tela bloqueada do celular. O texto é montado aqui.
- O widget do Android lê a carteira a cada 15 minutos, direto da API, sem passar pelo app.

## O que muda

1. **Duas coleções novas no banco nomeado,** com regras e testes: `/users/{userId}/safety/street` (a chave, o sal e o pedido pendente) e `/users/{userId}/trustedNetworks/{networkId}` (apelido e hashes).
2. **Push genérico.** Para um titular com o modo ligado, o título e o corpo da notificação não trazem ticker, preço nem valor. O aviso guardado em `notices` continua completo.
3. **Rota do widget.** `GET /api/v1/portfolio/widget` responde só `locked: true` para um titular com o modo ligado.

## O que não muda

- Autenticação, lista de acesso e limites de requisição.
- A API continua respondendo a um token válido em qualquer rede. A decisão do responsável (P-01 do app) é proteger o aparelho na mão errada, não a conta invadida.
- O perfil `/users/{userId}` não ganha campo: a regra de gravação dele está perto do limite de 1000 expressões.
- Nenhuma rota nova. O app lê e grava as duas coleções pelo SDK, como já faz com `devices`.
- A API não recebe nome de rede, identificador de ponto de acesso, endereço IP do cliente nem localização.

## Dependências

- `modo-rua` em `comprei-no-topo-app`: a Onda 1 de lá depende da tarefa 1.3 daqui; a validação final de lá depende da Onda 2 daqui.
- Nenhum pacote novo.

## Riscos

- **Leitura a mais por envio de push.** Um documento por titular com alerta disparado. Fica em cache de memória por 5 minutos.
- **Regra que o app não consegue cumprir.** As regras não sabem onde o aparelho está, então não impõem a espera de 1 hora. Elas validam forma, dono e limites. Está dito no design, para ninguém contar com o que não existe.
- **Widget antigo.** Um widget instalado antes desta mudança não conhece `locked`: recebe a resposta sem os campos da carteira e mostra "Sem dado". É o comportamento seguro.

## Fora de escopo

- Recusar requisições por rede, IP ou aparelho.
- Segundo fator no servidor (TOTP), App Check e verificação de passkey.
- iOS.
