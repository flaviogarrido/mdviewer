# Estado atual do projeto

> Fotografia em **2026-11-28**. Atualize este arquivo ao fim de cada sessão de trabalho relevante. As regras permanentes ficam no [CLAUDE.md](../CLAUDE.md).

## Onde paramos

- Branch `main` em `11d4306` (merge do PR #3), sincronizada com `origin/main` e sem alterações pendentes.
- Build Release com `-warnaserror` passa sem warnings. **236 testes passando** (`dotnet test MDViewer.slnx -c Release`).
- Nenhuma feature em andamento. A próxima tarefa ainda não foi definida.

## O que o app faz hoje

| Área | Comportamento |
|---|---|
| Início | Sem diálogo. Reabre a última pasta e o último arquivo. Sem nada a restaurar, mostra a página de boas-vindas. Uma pasta ou arquivo na linha de comando tem prioridade: um arquivo dentro da última pasta mantém essa pasta; fora dela, abre a pasta do próprio arquivo. |
| Pasta | File > Open Folder (`Ctrl+O`). A árvore é montada do zero e abre o 1º arquivo dela. `F5` / ⟳ atualiza a árvore. Também é possível arrastar uma pasta ou arquivo para a janela ou para o documento. |
| Arquivo avulso | File > Open File (`Ctrl+Shift+O`). Um arquivo fora da raiz entra na seção sintética **"Open files"** da árvore. |
| Painel | Fica à direita por padrão. **⇄** troca o lado e a divisória ajusta a largura (lado e largura são persistidos). |
| Navegação | Links entre `.md` abrem no viewer. Back com `Alt+←` (histórico limpo ao trocar de pasta). URL abre no navegador. Arquivo local não-Markdown pede confirmação. |
| Recarga | Um watcher no arquivo aberto re-renderiza e preserva a rolagem. Um arquivo apagado ou renomeado leva ao placeholder "No file selected". |
| Visual | Zoom de 25–500% (`Ctrl +/-/0`). Fullscreen `F11` (`Esc` sai; só layout, não é persistido). Tema Light/Dark/System pelo seletor da toolbar; a UI WPF, a barra de título e a página seguem o tema. |
| Open in Browser | `Ctrl+Shift+B`: grava o render em `%TEMP%\MDViewer_Browser` e abre no navegador padrão. |
| Reversa | Pasta com `.reversa/state.json` ganha as visões **Files / Skills / Flow / Map**: Flow tem Prev/Next (`Alt+PgUp/PgDn`) e um rodapé na página; Map mostra os 8 cenários com os comandos. Há também um guia "onde estou / próximo comando" com botão Copy, e Archive/Restore da extração em `_reversa_archive/`. As tabelas estão fixas para **Reversa 1.3.6**. |
| Removido | Impressão, export PDF/HTML e associação de arquivo `.md`. Na inicialização, o app remove do registro o que versões antigas deixaram. |

## Histórico recente (mais novo primeiro)

| Commit/PR | Entrega |
|---|---|
| PR #3 `bab74fb` | Fullscreen (feature 015) e Open in Browser (feature 016) |
| PR #2 `d47977d`, `3a9f00f`, `ecf44f2`, `737fb63` | Visões Skills/Flow alinhadas ao mapa (014), página Map (013), guia Reversa (012), Archive/Restore (011) |
| PR #1 `56c7f77`, `100cfd4`, `25b8f6d` | Visão Reversa (010). Extração do `FolderViewModel`. Passe de qualidade: CSP com nonce, Mermaid `strict`, temas para menus, tooltips e scrollbars, versões de pacote fixas, projeto de testes e job de testes no CI |
| `5de3941` | Suporte a pastas: treeview, última pasta/arquivo, Open Folder |
| anteriores | Export unificado, navegação por links, rolagem preservada na recarga, correção de imagens relativas |

Os números de feature (001, 005, 010–016) e as siglas D-xx/RN-xx vêm dos artefatos Reversa do próprio projeto (`_reversa_forward/`, `_reversa_sdd/`...). Esses artefatos estão no `.gitignore` e **não estavam no disco** nesta data.

## Pendências e ideias conhecidas

- [ ] **`README.md` desatualizado.** Ainda fala em Open file com `Ctrl+O`, Print, Export PDF e associação de arquivo, e não cita pastas, Reversa, tema, fullscreen nem Open in Browser.
- [ ] **CI ainda usa `dotnet-quality: preview`.** Não é mais necessário, porque o .NET 10 já é GA.
- [ ] O `MainWindow.xaml.cs` continua grande (~1700 linhas). Candidatos a extração: mapa Reversa, archive e layout/fullscreen.
- [ ] **Bug: âncora em outro arquivo** (`outro.md#secao`). Em `HandleLinkNavigation`, o `scrollIntoView` roda logo após o `NavigateToString`, antes de a página nova carregar, então a rolagem não acontece. Correção: guardar a âncora e aplicá-la ao receber `render-complete`, como já é feito com `_pendingScrollRatio`.
- [ ] **Bug: links com `%20` e outros caracteres codificados.** O `href` não passa por `Uri.UnescapeDataString` antes do `Path.Combine`/`File.Exists`, então `meu%20arquivo.md` não abre.
- [ ] A árvore não se atualiza sozinha quando arquivos são criados ou apagados na pasta (só via `F5`).

## Ambiente desta máquina

- O restore do NuGet falha com 401 por causa de um feed privado. Veja o contorno em [CLAUDE.md](../CLAUDE.md#comandos).
- Windows 11, SDK .NET 10.0.404, VS Code com a extensão C#, que às vezes trava o `MainWindow.g.cs`. Nesse caso, basta repetir o build.
