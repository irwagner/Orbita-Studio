# GitHub Auto-Publish e Sync Seguro na Abertura

> Primeira melhoria do fork Orbita Studio (branch `feature/github-auto-publish`).
> Regra do dono: todo projeto criado no Orbita já sobe para o GitHub,
> sempre privado, sem travar a criação quando não dá para publicar.
> E ao abrir o Orbita, ele busca atualização sem embolar edição local.

## O que muda

### 1. Todo projeto novo vira repo privado no GitHub
- Ao criar um projeto em `StudioFiles.CreateProject`, o Orbita tenta publicar
  o workspace no GitHub como repositório **privado — sempre, sem exceção
  e sem flag para público nesta versão**.
- O nome do repo é o nome do projeto "slugificado": minúsculas, hífen,
  sem acento e sem espaço. Ex.: `Atlas v3 — Piloto` vira `atlas-v3-piloto`.
- Antes do primeiro push, o Orbita garante um `.gitignore` com
  `.env`, `.env.*`, `node_modules/`, `bin/`, `obj/`, `*.sqlite*` e faz o
  commit inicial. **`.env` e segredos nunca entram no commit.**
- O resultado fica guardado em `projeto.json`:
  - `GithubRepo` — ex. `irwagner/atlas-v3-piloto`
  - `GithubUrl` — ex. `https://github.com/irwagner/atlas-v3-piloto`
  - `GithubPrivate` — sempre `true` quando publicado
  - `GithubPendingSync` — `true` quando a publicação não completou
  - `GithubLastSyncUtc` — último push com sucesso
  - `GithubLastError` — motivo curto da última falha (nunca contém token)
- `projeto.json` antigo continua funcionando: os campos novos são opcionais
  e o padrão é "sem GitHub".

### 2. Como ele publica (ordem de tentativa)
1. **`gh` (GitHub CLI)** — `gh repo create <slug> --private --source <workspace> --remote origin --push --confirm`,
   quando o `gh` está instalado e autenticado (`gh auth status`).
   Se o repo já existir no GitHub, ele adota o remote existente em vez de falhar.
2. **API do GitHub** — `POST /user/repos` com token de `ORBITA_GITHUB_TOKEN`
   (ou `gh auth token` quando não há env). Depois `git remote add origin` + push.
3. **Sem gh e sem token** — não trava nada: o projeto é criado só local,
   marcado como `GithubPendingSync=true`, com o motivo em `GithubLastError`
   e no log `orbita/github-sync.log` (dentro da pasta de dados).

Se o `remote origin` já existir no workspace (pasta vinculada, por exemplo),
o Orbita **não altera o remote**: registra o que encontrou e deixa o push
para o sync manual.

### 3. Retentar manualmente
- Endpoint: `POST /api/projects/{id}/github-sync` — retenta a publicação
  do projeto (mesmo fluxo do item 2, sem recriar o repo se já existir).
- O status do GitHub de cada projeto aparece em `GET /api/state`
  (dentro de cada projeto) e o último status da abertura em `state.github`.

## Sync seguro na abertura (anti-embolo)

Na abertura, antes de abrir o navegador, o Orbita verifica atualização
**somente com `fetch`** — nunca pull automático cego. Vale para o próprio
repo Orbita-Studio (quando há checkout local) e para cada workspace de
projeto que seja um repo Git.

### Regra central: com sujeira, não mexe em nada
Se o working tree estiver sujo, o Orbita **NÃO** faz merge, **NÃO** faz
pull e **NÃO** dá stash automático. Sujo, aqui, é qualquer um destes:
- arquivo modificado, novo ou deletado (`git status --porcelain`);
- stash presente (`git stash list`);
- merge, rebase ou cherry-pick em andamento;
- lock de outra operação Git (`index.lock`);
- worktree de missão ativa (`git worktree list` com worktree vinculada —
  é o caso normal quando há missão em andamento).

Nesse caso ele:
1. Cria uma branch de backup `orbita/local-<yyyyMMdd-HHmm>` apontando
   para o HEAD atual (a sua edição fica guardada numa branch com nome e hora);
2. Registra no log `orbita/github-sync.log`;
3. Expõe o aviso em `GET /api/state` (`github.startup`, status
   `dirty-backup`), e segue a abertura normalmente.

Ou seja: você edita o arquivo pela sua IA no PC, abre o Orbita, e a sua
edição continua lá — nada é sobrescrito, nada some.

### Quando está limpo
- **Atrás do remote e limpo** → só fast-forward
  (`git merge --ff-only @{u}`). Sem merge de verdade, sem conflito.
- **À frente do remote** → não envia nada, só avisa (`ahead`).
- **Divergiu (local e remote andaram)** → não mescla: cria branch de
  backup e avisa (`diverged`). Você resolve manualmente.
- **Sem remote ou sem rede** → não trava a abertura: loga e segue
  (`no-network` / `no-upstream`).

## Variáveis de ambiente

| Variável | Padrão | Efeito |
|---|---|---|
| `ORBITA_GITHUB_SYNC` | ligado | `0` desliga só o auto-publish de projeto novo. O sync manual continua funcionando. |
| `ORBITA_AUTO_UPDATE` | ligado | `0` desliga só a verificação de atualização na abertura. |
| `ORBITA_GITHUB_TOKEN` | — | Token do GitHub (classic ou fine-grained com `repo`) usado só no fallback via API. Nunca vai para log, erro ou `projeto.json`. Prefira `gh auth login`. |
| `ORBITA_REPO_PATH` | — | Caminho do checkout do Orbita-Studio, quando o app não roda de dentro do repo. |

## Log

Toda publicação, falha e verificação de abertura vai para
`orbita/github-sync.log` dentro da pasta de dados
(`CENTRAL_DATA` ou `%LOCALAPPDATA%\CentralProducao\dados\orbita\`).
O log nunca contém token.

## Como testar no Windows

Pré-requisitos: Git instalado, `gh` instalado e autenticado
(`gh auth login` e `gh auth status` mostrando a conta), Orbita rodando
a partir desta branch.

### 1. Criar projeto e ver o repo privado
1. No Orbita, crie um projeto chamado, por exemplo, `Teste Auto Publish`.
2. Abra `github.com/irwagner/teste-auto-publish` no navegador:
   o repo deve existir e mostrar **Private**.
3. Em `projeto.json` do projeto, confira `GithubRepo`,
   `GithubPrivate: true` e `GithubPendingSync: false`.
4. Confira o log em `orbita/github-sync.log`.

### 2. Sem gh/token, não trava
1. Feche o Orbita, renomeie temporariamente o `gh` do PATH
   (ou rode com `ORBITA_GITHUB_TOKEN` vazio e `gh` deslogado) e crie
   um projeto.
2. O projeto deve ser criado normalmente, com
   `GithubPendingSync: true` e o motivo em `GithubLastError`.
3. Restaure o `gh`, chame `POST /api/projects/{id}/github-sync`
   (ou recrie o teste pelo endpoint) e confira que o repo aparece.

### 3. Editar local e abrir o Orbita sem perder a edição
1. Com o Orbita fechado, edite um arquivo no checkout do Orbita-Studio
   (ex.: acrescente uma linha no `README.md`) e **não** commite.
2. Abra o Orbita.
3. Confira em `GET /api/state` → `github.startup` o status
   `dirty-backup` com a branch `orbita/local-<data-hora>`.
4. Confira que a sua edição continua no arquivo e que existe a branch
   de backup (`git branch --list "orbita/local-*"`).
5. Faça commit da edição e abra o Orbita de novo: com o tree limpo,
   se houver commit novo no remote, ele aplica fast-forward.

### 4. Testes automatizados
```powershell
dotnet run --project tests/Orbita.Tests
```
Os testes incluem: slugify, compatibilidade de `projeto.json` antigo,
criação com sync desligado, e o anti-embolo (repo sujo cria backup e
não faz merge; repo limpo atrás do remote faz fast-forward).

## O que NÃO faz (nesta versão)
- Não muda a visibilidade do repo Orbita-Studio (continua público).
- Não faz push automático de projeto existente — só de projeto novo
  e do retry manual.
- Não resolve conflito nem faz merge de divergência — avisa e deixa
  para você resolver.
- Não publica nada sem `gh` autenticado ou token: sem credencial,
  fica pendente.
