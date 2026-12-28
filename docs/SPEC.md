# ClaudeDeck — spécification v1

## 1. Objectif et contraintes

Utiliser un Stream Deck Mini (6 touches LCD 80 × 80, 3 × 2) comme moniteur d'activité de Claude Code sous Windows 10.

- Fonctionner **sans pilote ni logiciel Elgato** : accès HID direct.
- Tourner en arrière-plan (icône de notification), démarrer avec Windows, sans droits administrateur.
- Ne jamais gêner Claude Code : hooks non bloquants, aucune décision de permission prise par ClaudeDeck.
- Sessions suivies : CLI (Windows Terminal, terminal VS Code) et extension VS Code. Sessions cloud hors périmètre v1.

## 2. Architecture

```
Claude Code ──hooks « http »──────────────► POST /hook ─┐
     │                                                  │      ┌──────────────┐
     └─status line─► claude-deck.exe statusline         ├─────►│ SessionTracker│──┐
                         └──► POST /statusline ─────────┤      └──────────────┘  │
                                                        └─────►│ PlanUsageStore│──┤
Admin API (cost_report) ◄── UsageService ──────────────────────►              ──┤
/api/oauth/usage ◄────────┘                                                     ▼
                                                    DeckController ─ KeyViewBuilder ─ KeyRenderer (Skia)
                                                         │                              │
                         Stream Deck Mini ◄── DeviceWriter ◄── images ──────────────────┘
                         (HidSharp)      ──► appuis ──► focus fenêtre (Win32) / rafraîchissement
                         Page web locale ◄── /settings, /preview, /api/*
```

| Projet | Rôle |
|---|---|
| `src/ClaudeDeck.Core` (net8.0) | Tout le métier, multiplateforme : état, jauges, rendu, HID, serveur HTTP, installateur de `settings.json`. |
| `src/ClaudeDeck` (net8.0-windows) | Exécutable Windows : icône de notification, focus des fenêtres, DPAPI, démarrage auto (sur demande), commandes `statusline` / `install` / `uninstall`. |
| `src/ClaudeDeck.Sim` | Simulateur multiplateforme (daemon sans matériel, scénario de démo, galerie PNG). |
| `tests/ClaudeDeck.Tests` | Tests xUnit (machine à états, répartition, jauges, BMP, installateur, serveur HTTP). |

## 3. Intégration Claude Code

### Hooks

Ajoutés à `~/.claude/settings.json` (sans matcher = tous) pour : `SessionStart`, `SessionEnd`, `UserPromptSubmit`,
`PreToolUse`, `PostToolUse`, `PostToolUseFailure`, `PermissionRequest`, `PermissionDenied`, `Notification`, `Stop`,
`StopFailure`, `Interrupt`, `SubagentStart`, `SubagentStop`, `PreCompact`, `PostCompact`, `PostModelSwitch`.

```json
{ "hooks": [ { "type": "http", "url": "http://127.0.0.1:47777/hook", "timeout": 3,
               "headers": { "X-ClaudeDeck-Token": "<jeton aléatoire>" } } ] }
```

`SessionStart` n'accepte que les hooks `command` : il lance `claude-deck.exe hook` (forme `args`, sans shell, `async`),
qui transmet le JSON au même endpoint en ajoutant `X-ClaudeDeck-Client-Pid` (son processus parent, Claude Code). Comme il
est asynchrone, il peut arriver après le premier prompt : un tour commencé depuis moins de 10 s n'est pas remis à zéro.

```json
{ "hooks": [ { "type": "command", "command": "C:\\Outils\\ClaudeDeck\\claude-deck.exe", "args": ["hook"],
               "async": true, "timeout": 5 } ] }
```

Le daemon répond `200` avec un corps vide (= « exit 0 sans sortie ») : aucune influence sur Claude Code.
Une connexion refusée (daemon arrêté) est une erreur non bloquante.

**Identification du processus** : à la première requête d'une connexion TCP, le daemon cherche dans la table TCP
(`GetExtendedTcpTable`) le PID propriétaire du port client : c'est le processus Claude Code. Il sert à
(a) retrouver la fenêtre hôte en remontant les parents (claude → shell → `WindowsTerminal.exe` / `Code.exe`),
(b) oublier la session quand le processus meurt sans `SessionEnd`.

### Titres des conversations

Quand plusieurs sessions suivies ont le même dossier, le daemon lance `claude agents --json` (avec l'exécutable de l'une
d'elles : l'extension VS Code embarque le sien), au changement puis chaque minute. Il en tire le titre de chaque session
(le nom provisoire « dossier-3f » est ignoré) et retire une session absente de deux lectures de suite alors que son
processus en héberge une autre.

### Status line

`claude-deck.exe statusline` lit le JSON sur stdin, le transmet au daemon (`POST /statusline`, 800 ms max), puis
affiche la status line préexistante de l'utilisateur (exécutée via Git Bash, sinon PowerShell) ou un texte compact
`Opus 5.5 · ctx 34% · 5h 23% →17:00 · 7j 41%`. Champs utilisés : `rate_limits.five_hour|seven_day.used_percentage|resets_at`,
`model.display_name`, `context_window.used_percentage`, `workspace.*`, `session_name`, `cost.total_cost_usd`.

## 4. Machine à états des sessions

| Événement | Effet |
|---|---|
| `SessionStart` | → Au repos (création) |
| `UserPromptSubmit` | → Travaille, début du tour |
| `PreToolUse` | → Travaille, outil courant ; `AskUserQuestion` / `ExitPlanMode` → En attente (question) |
| `PermissionRequest`, `Notification[permission_prompt]` | → En attente (permission) ; **question** si l'outil est `AskUserQuestion` / `ExitPlanMode` (l'extension VS Code fait passer les questions par le circuit des permissions), si l'attente en cours est déjà une question, ou si le message parle de question |
| `Notification[elicitation_dialog \| elicitation_url_dialog \| agent_needs_input]` | → En attente (question) |
| `PostToolUse`, `PostToolUseFailure`, `PermissionDenied` | → Travaille, plus d'outil courant, **si** aucune attente ne subsiste |
| Attentes multiples | une par agent et par outil ; la plus ancienne est affichée. Levée par la fin de cet outil, par l'outil suivant du même agent (après 3 s), par `SubagentStop`, `Stop`, `Interrupt` ou un nouveau prompt. L'activité d'un autre agent ne l'efface pas |
| Permission sans `permission_prompt` au bout de 8 s | considérée comme accordée → Travaille ; rétablie si le rappel arrive ensuite |
| `Interrupt` | → Au repos ; attentes et agents oubliés, fins d'outils tardives ignorées |
| `Notification[idle_prompt]` | si Travaille/En attente/Compaction → Au repos (tour interrompu, sans `Stop`) |
| `Stop` | → Terminé, **sauf** s'il reste des agents : d'après `background_tasks` (types `subagent`, `workflow`, `teammate`, `cloud session` ou leurs noms internes) ou, **si cette liste est absente**, des sous-agents démarrés (`SubagentStart`) sans `SubagentStop` (l'agent intégré `web-fetch`, dont la fin n'est pas signalée, est ignoré). La session reste alors « au travail », chrono compris, jusqu'au `SubagentStop` du dernier agent, au `Stop` suivant ou au rappel `idle_prompt`. Un événement portant un `agent_id` après la fin du tour (activité d'un sous-agent) remet la session « au travail » et reprend le chrono du tour |
| `Stop` sans agent mais avec une commande `shell` en cours | → **Tâche de fond** (roue crantée, nom de la commande, chrono conservé) jusqu'au tour suivant de Claude ou jusqu'à une liste `background_tasks` sans shell ; `monitor` et `MCP task` ne comptent pas |
| `StopFailure` | → Erreur, cause d'après `error` ; `rate_limit` : tuile « Limite » avec l'heure de retour du forfait |
| `PreCompact` / fin de compaction (hors sous-agent) | → Compaction, puis retour à « au travail » si un tour est en cours, sinon à l'état d'avant (terminé, erreur) ou au repos. Fin de compaction : `PostCompact`, `SessionStart` (source `compact`), `SubagentStop` de l'agent interne qui compacte (`agent_type` vide), ou 3 min sans événement |
| `SubagentStart` / `SubagentStop` | ensemble des agents en cours par `agent_id` (un `SubagentStop` d'agent interne de Claude Code, sans `SubagentStart`, est ignoré) ; `background_tasks` de `SubagentStop` met à jour les agents d'arrière-plan, **sans compter l'agent qui s'arrête**, encore listé « running » dans son propre `SubagentStop`. Nombre d'agents actifs affiché « ×N » à droite de l'animation de travail, à 50 % d'opacité, l'animation étant alors décalée de 2 px à gauche (rien à zéro) |
| `SessionStart.model`, `PostModelSwitch.to_model` | modèle affiché (« claude-opus-5-5 » → « Opus 5.5 ») ; aussi mis à jour par la status line (`model.display_name`) et par la lecture du transcript (`transcript_path`, dernière réponse de l'agent principal, après chaque événement et toutes les 15 s au travail) — et par le champ `model` des hooks de l'agent principal (Claude Code ≥ 2.1.345). Le transcript donne aussi le remplissage du contexte (jetons d'entrée + cache) , rapporté au seuil de **compaction automatique** : 400 000 jetons pour les modèles à fenêtre native de 1 M, sinon la taille de la fenêtre. Celle-ci vient des hooks (`context_window.context_window_size`) ou de la status line ; à défaut elle est supposée d'après le modèle et le % est affiché « ≈ » |
| `cwd` | seul le premier dossier de l'agent principal compte (ou le dossier de départ déduit de `transcript_path`) : ni les `cd` ni les worktrees des sous-agents ne changent le nom |
| `SessionEnd` | suppression |
| appui sur la touche | Terminé/Erreur → Au repos |
| maintenance (10 s) | Terminé/Erreur → Au repos après 30 min ; suppression si processus mort ou 12 h sans événement |

**Animation de démarrage** (`StartupAnimation`, 3 s, réglage `display.startupAnimation`) : une matière par touche, ouverte par
un signal qui parcourt chaque rangée ; fonction du seul temps écoulé, rendue à 20 images/s. Jouée une fois par lancement, à la
première connexion du Stream Deck ; fondu vers l'affichage normal à partir de 2,42 s.

**Contexte consommé** : % écrit à droite de la ligne du bas, dès qu'il est connu, sauf attente et limite atteinte ;
demi-espace avant « % », chiffres à largeur fixe. Orange à 90 %, rouge à 95 %, sinon couleur du texte. Au repos, la partie
gauche est l'heure de fin du dernier tour (`PromptSince`), conservée quand « terminé » s'estompe.

**Répartition sur 3 touches** : tri par priorité (attente 0, erreur 1, travaille/compaction 2, terminé 3, repos 4)
puis activité récente ; affectations collantes (une session affichée ne cède sa touche qu'à une priorité supérieure) ; « +N » (bleu si une session masquée attend) sur la 3ᵉ touche.

## 5. Jauges

| Touche | Source | Rafraîchissement |
|---|---|---|
| Session 5 h | status line `rate_limits.five_hour`  ; `GET https://api.anthropic.com/api/oauth/usage` (non documenté) | à chaque status line ; OAuth toutes les 5 min si aucune donnée fraîche |
| Semaine | idem, `seven_day` | idem |
| Bas à droite : logo (défaut) | Motif vectoriel, ou image de l'utilisateur (`display.logoImagePath`). Appui : ouvre `display.logoUrl` (défaut `https://claude.ai/new`, http/https seulement) via le navigateur par défaut ; avec `display.logoUrlNewWindow`, lance l'exécutable du navigateur (lu dans `UrlAssociations\https\UserChoice`) avec `-new-window` / `--new-window` | — |
| Bas à droite : API 7 j (option `display.bottomRightKey = "api"`) | `GET /v1/organizations/cost_report?bucket_width=1d` (clé Admin ou clé personnelle sans espace de travail ; compte d'organisation requis ; montants en cents) | 15 min, ou appui |

Seuils de couleur : bleu < 90 %, orange < 95 %, rouge ≥ 95 %. Donnée de plus de 30 min : grisée et préfixée `~`.
Trait blanc : part écoulée de la fenêtre (5 h ou 7 j). Les deux sources arrondissent différemment `resets_at` : à moins de
2 min d'écart, c'est la même fenêtre. Fenêtre dont `resets_at` est passé : « réinitialisé ».

**Solde estimé** = solde saisi − (dépense depuis le début du jour UTC de saisie − dépense de ce jour déjà constatée
au moment de la saisie). Le rapport de coûts n'ayant qu'une granularité journalière, la « ligne de base » évite de
compter deux fois la dépense de la journée de saisie. Alerte (fond rouge) sous un seuil configurable (5 $).

## 6. Protocole HID du Stream Deck Mini

VID `0x0FD9`, PID `0x0063` (Mini) ou `0x0090` (Mini MK.2) — liste configurable.

| Opération | Rapport |
|---|---|
| Image d'une touche | Sortie, 1024 octets : `02 01 <page> 00 <dernière> <touche+1> 00…` (16 octets) + 1008 octets de BMP |
| Luminosité | Fonction : `05 55 AA D1 01 <0-100>` |
| Réinitialisation | Fonction : `0B 63` |
| Touches | Entrée : `01 <k1> … <k6>` (0/1) |

Animations : horloge en millisecondes (clignotement 1 Hz, trois points de l'extension VS Code en 10 pas de 144 ms, astérisque 14 étapes égales sur 2 s, déphasé d'un tiers de cycle par touche, ou GIF
personnel décodé par SkiaSharp), rendu à `display.animationFps` (12 par défaut) ; une image n'est renvoyée que si
la touche a changé.

Image : BMP 24 bits 80 × 80 (lignes de bas en haut, BGR), après rotation 90° anti-horaire puis miroir vertical
(= transposition). Rotation et miroirs sont configurables et vérifiables avec la mire de test.

Écriture sur un thread dédié qui ne garde que la dernière image par touche (les images intermédiaires d'une animation
sont sautées si l'USB est plus lent). Reconnexion automatique (notification USB + nouvelle tentative toutes les 5 s).

## 7. API HTTP locale (127.0.0.1:47777)

| Route | Jeton | Rôle |
|---|---|---|
| `POST /hook` | oui | hooks Claude Code |
| `POST /statusline` | oui | JSON de status line → texte |
| `GET /settings`, `GET /preview` | — | pages (le jeton y est injecté) |
| `GET /key/{0-5}.png` | — | image courante d'une touche |
| `GET /api/state` | oui | état complet (JSON) |
| `POST /api/press/{k}`, `/api/test-pattern`, `/api/refresh` | oui | actions |
| `POST /api/settings`, `/api/admin-key`, `/api/balance` | oui | configuration |
| `POST /api/install`, `/api/uninstall` | oui | intégration Claude Code |

Contrôles : en-tête `Host` ∈ {`127.0.0.1:port`, `localhost:port`}, `Origin` absent ou local pour `/api/*`,
comparaison du jeton à temps constant ; pages non affichables dans un cadre (`X-Frame-Options`, `frame-ancestors`). Serveur HTTP/1.1 maison (keep-alive, chunked, `Expect: 100-continue`) :
`HttpListener` exigerait des droits administrateur pour `127.0.0.1` sous Windows.

## 8. Distribution et antivirus

Binaire non signé : pour limiter les faux positifs heuristiques, ClaudeDeck évite les comportements typiques des
logiciels malveillants.

| Évité | Remplacé par |
|---|---|
| Exécutable unique compressé, extraction de DLL natives dans `%TEMP%` | Publication en dossier classique (variantes « light » framework-dependent et « portable ») |
| Auto-copie dans `%LOCALAPPDATA%` | Exécution sur place ; l'intégration pointe vers l'emplacement courant, avec alerte si l'exécutable a été déplacé |
| Inscription automatique dans la clé `Run` | Option explicite du menu |
| Saisie clavier synthétique (`keybd_event`) pour forcer le premier plan | `SetForegroundWindow` + `AttachThreadInput` ; sinon clignotement dans la barre des tâches |

Restent nécessaires et assumés : lecture de la table TCP et de l'arborescence des processus (identifier la fenêtre
de la session), DPAPI (clé Admin), lecture optionnelle de `~/.claude/.credentials.json` (source OAuth, désactivable). Piste : signature via un programme gratuit pour projets open source (ex. SignPath Foundation) ou Azure Trusted Signing.

## 9. Validation sur le matériel (à faire par l'utilisateur)

1. Mire de test : orientation correcte sur les 6 touches.
2. Appuis : chaque touche physique déclenche l'action attendue (focus pour 1-3, rafraîchissement pour 4-6).
3. Débrancher / rebrancher, mise en veille / réveil : l'affichage revient seul.
4. Session CLI dans Windows Terminal et dans VS Code, puis extension VS Code : états, durées, focus.
5. Permission demandée : la touche clignote en bleu pendant 10 s ; elle repasse à l'orange du travail après réponse.

## 10. Pistes v2

Sessions claude.ai/code (extension Firefox ou hooks cloud + relais), extension VS Code pour cibler le bon terminal
ou onglet, approbation des permissions depuis le deck (hook `PermissionRequest` bloquant), autres modèles de Stream Deck.
