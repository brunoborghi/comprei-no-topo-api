# Proposta: Domínio próprio no login OAuth da API

## Por quê

A página `GET /api/v1/oauth/authorize` abre o login do Google por `manifest-camera-vlhpf.firebaseapp.com`. O app já usa `auth.compreinotopo.borghi.dev.br`. O código lia `FIREBASE_AUTH_DOMAIN`, mas o deploy não a enviava, então não havia como escolher.

## O que muda

- O padrão do projeto `manifest-camera-vlhpf` passa a ser `auth.compreinotopo.borghi.dev.br`. Outro projeto continua em `{projeto}.firebaseapp.com`.
- `FIREBASE_AUTH_DOMAIN` vira variável do repositório, levada pelo deploy. Vazia, vale o padrão. Só aceita um host.

## O que não muda

Rotas, PKCE, emissão do token, clientes e endereços de retorno. Os tokens emitidos continuam válidos.

## Conferir antes de mesclar (titular)

1. No cliente OAuth Web do Google Cloud, em URIs de redirecionamento autorizados: `https://auth.compreinotopo.borghi.dev.br/__/auth/handler`. Manter o de `firebaseapp.com`, para a volta.
2. No Firebase Authentication, em domínios autorizados: o host de `PUBLIC_API_ORIGIN` e `auth.compreinotopo.borghi.dev.br`.
3. `https://auth.compreinotopo.borghi.dev.br/__/auth/handler` responde pelo Firebase Hosting do mesmo projeto.

## Reversão

Definir a variável do repositório `FIREBASE_AUTH_DOMAIN=manifest-camera-vlhpf.firebaseapp.com` e publicar de novo. Nada muda nos dados.
