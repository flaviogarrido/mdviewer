# CLAUDE.md — MDViewer

Visualizador de Markdown + Mermaid para Windows: WPF, .NET 10 (`net10.0-windows`), WebView2.
O usuário abre uma **pasta**; um painel com treeview (direita por padrão, pode ir para a esquerda) lista os `.md`/`.markdown` e as subpastas. Selecionar um arquivo o exibe. Se a pasta tiver o framework **Reversa** (`.reversa/state.json`), aparecem as visões Skills e Flow, as páginas Status e Map, o guia "próximo comando" e as ações de arquivar/restaurar a extração.

Estado atual do trabalho, pendências e histórico recente: **[docs/estado-atual.md](docs/estado-atual.md)**. Leia antes de começar uma tarefa.

## Comandos

```bash
dotnet build MDViewer.slnx -c Release -warnaserror   # igual ao CI: warning quebra o build
dotnet test  MDViewer.slnx -c Release --no-build     # xUnit, ~236 testes, ~3 s
dotnet run --project MDViewer [-- "caminho\pasta-ou-arquivo"]
dotnet publish MDViewer/MDViewer.csproj -p:PublishProfile=SingleFile   # EXE único em MDViewer/bin/publish/
```

**Restore nesta máquina:** o NuGet global tem um feed privado (`flaviogarrido.pkgs.visualstudio.com`) que responde 401, e o restore falha com NU1301. Contorno: restaurar com um `nuget.config` temporário, fora do repo, que contenha só o nuget.org (`<clear/>` + `https://api.nuget.org/v3/index.json`):
`dotnet restore MDViewer.slnx --configfile <caminho>\nuget.config`. Depois disso, use `--no-restore`. Não altere o NuGet.config global do usuário nem adicione um `nuget.config` ao repo sem pedir.

Se o build reclamar que `obj\...\MainWindow.g.cs` "is being used by another process", foi a extensão C# do VS Code: basta repetir o build.

## Arquitetura

| Camada | Onde | Papel |
|---|---|---|
| Entrada | `App.xaml.cs` | Aplica o tema antes da 1ª janela, verifica o runtime WebView2, limpa resíduos de versões antigas (`SettingsService.RemoveObsoleteValues`, `LegacyFileAssociation.Remove`) e cria `MainWindow`. Não há `StartupUri`. |
| Janela | `MainWindow.xaml(.cs)` (~1700 linhas, dividido em `#region`s) | WebView2, menu/toolbar, abertura de arquivo/pasta, watcher, navegação, mapa/arquivo Reversa, drag&drop, layout do painel, Open in Browser, fullscreen, zoom, tema, atalhos |
| ViewModels | `ViewModels/` | Lógica sem controles WPF, testável: `FolderViewModel` (raiz, árvore, visões Reversa, seção "Open files", seleção), `NavigationHistory`, `ZoomLevel`, `FullscreenLayout` |
| Serviços | `Services/` | `MarkdownRenderService` (Markdig → template), `FolderTreeService` (varredura), `Reversa*Service` (o `ReversaStatusService` lê o `state.json` e monta a página Status; o `FlowExportService` gera o ZIP do Flow com o `index.html` offline, a partir de `Assets/flow-export.html`), `SettingsService` (registro), `ThemeService`/`ThemeApplier`, `BrowserExport`, `FlowNavigator`, `NativeMethods` |
| Modelos | `Models/` | `FileTreeNode` (nó da árvore com INPC; também representa seção/grupo sintéticos), records Reversa |
| UI/tema | `Themes/Light.xaml`, `Dark.xaml`, `Controls.xaml` | Cores em dicionários trocados em runtime por `ThemeApplier`. Use `DynamicResource`, nunca cor fixa no XAML. |
| Página | `Assets/template.html` (embutido) + `Assets/mermaid.min.js` (embutido, copiado para `%TEMP%\MDViewer_Assets` a cada início) | |

**Ponte WebView2:**
- O host só exibe HTML via `NavigateHost()` → `NavigateToString`. `NavigationStarting` cancela qualquer navegação que o app não iniciou.
- Virtual hosts: `assets.local` serve o mermaid; `mddoc.local` serve a pasta do documento, para as imagens relativas.
- Mensagens da página (`postMessage`):
  - `"render-complete"`: o Mermaid terminou; o host restaura a posição de rolagem.
  - JSON `{type: navigate|flow|skill|copy|doc}`: tratadas em `InitializeWebView`. As páginas do app (Map, Status) mandam só um nome ou índice; o caminho aberto e o texto copiado vêm do modelo.

**Segurança (não regredir):**
- O template usa CSP com nonce por render. Scripts e handlers inline dos documentos ficam bloqueados.
- O Mermaid roda em modo `strict`.
- Os placeholders do template (`{{NONCE}}`, `{{BASE_URI}}`, `{{TITLE}}`, ...) são substituídos **antes** de inserir o conteúdo, para que o documento não injete placeholders.
- Arquivo local não-Markdown só abre com confirmação.
- Menu de contexto e atalhos do navegador ficam desligados.
- `testdata/seguranca/` tem os casos de teste manuais.

**Escrita em disco:**
- O app é somente leitura em relação à pasta aberta, com uma única exceção: `ReversaArchiveService` (Archive/Restore). Ele só age após confirmação, e as operações são tudo-ou-nada, com journal e rollback.
- "Open in Browser" grava apenas em `%TEMP%\MDViewer_Browser`, nunca ao lado do documento.
- "Export flow as ZIP" grava só o ZIP no caminho escolhido pelo usuário (temporário ao lado e move no fim). O `index.html` exportado tem CSP própria com nonce; os dados vão em JSON com `<`/`>` escapados.

**Preferências** (`HKCU\Software\MDViewer`): `LastFolder`, `LastFile`, `TreeOnLeft`, `TreeWidth`, `Theme` (Light/Dark/System). Uma preferência nova vai no `SettingsService`, sempre best-effort (erro de registro é ignorado). Um valor que deixar de ser usado entra em `ObsoleteValues`.

**Árvore:** pastas antes de arquivos, ordenação natural (`StrCmpLogicalW`). Pastas sem Markdown são podadas. Ficam fora, pelo nome exato, as pastas de dependência/build/VCS de ecossistemas (`ExcludedDirectories` em `FolderTreeService`). Nomes genéricos (`build`, `dist`, `lib`...) ficam de propósito, porque podem conter documentação. Pastas ocultas e junções/symlinks aparecem, mas uma junção circular é descartada e a varredura termina (`testdata/arvore/criar-pasta-teste.ps1` monta esse caso fora do repo).

**Funções removidas de propósito:** impressão, export PDF/HTML e associação de arquivo `.md`. Não as reintroduza sem pedido.

## Convenções

- Código, comentários, textos de UI, README e mensagens de commit em **inglês**. Conversa com o usuário e `testdata/` em **português**.
- Os comentários explicam o *porquê* e citam a feature quando ela existe ("feature 011", "D-01", "RN-11"). Essas siglas vêm dos artefatos Reversa (`_reversa_forward/` etc.), que são gitignored e podem não existir no disco.
- Toda lógica nova que não depende de controles WPF vai para ViewModel/Service e ganha teste em `MDViewer.Tests` (xUnit; `TempFolder` cria pastas de rascunho). `InternalsVisibleTo` já está configurado.
- Versões de pacote são exatas (sem `*`). Ao atualizar uma, rode build + testes.
- Fluxo git: branch `feature/<nome>` → PR para `main` (os PRs #1–#3 seguiram esse padrão). O CI (`.github/workflows/build-and-publish.yml`) roda build `-warnaserror` + testes em push/PR, e publica o EXE/release em tags `v*`.
- Commits terminam com a linha `Co-Authored-By` indicada pelo harness.

## Armadilhas

- **Este `CLAUDE.md` é versionado** (o `.gitignore` ainda ignora `.claude/`, por causa do Reversa). Se uma (re)instalação do Reversa reescrever o arquivo, revise o diff e preserve o conteúdo do projeto antes de commitar.
- O WebView2 é uma janela nativa (problema de "airspace"): controles WPF não ficam por cima dele. Para isso, use a página HTML ou um `Popup`.
- Os testes usam `UseWPF` e só rodam no Windows.
- O `README.md` descreve as funções e os atalhos para o usuário. Atualize-o quando mexer em funcionalidades.
