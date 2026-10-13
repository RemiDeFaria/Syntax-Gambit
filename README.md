# Syntax Gambit

Jeu d'auto-battler en 2D pour 1 à 4 joueurs. Chaque joueur programme ses pièces avec des règles
(**SI** condition **ALORS** action), puis le combat se déroule tout seul, en simultané. Le dernier roi en vie gagne la manche.

## Lancer le jeu (joueurs)

1. Télécharge le **zip du jeu** (dossier build.zip).
2. Dézippe **tout le dossier**.
3. Lance `Syntax Gambit.exe`.
4. Si Windows demande d'autoriser le jeu sur le réseau, accepte.

## Jouer

### Seul ou avec des bots
Menu → **Jouer seul / en local**. Les équipes B, C et D sont des bots (modifiable dans l'écran de jeu).

### En ligne avec des amis (par code, sans IP)
- **L'hôte** : menu → onglet **Internet (code)** → **Créer une partie**. Un code s'affiche dans le salon
  (bouton *Copier*). Il l'envoie à ses amis.
- **Les amis** : menu → onglet **Internet (code)** → saisir le code → **Rejoindre avec ce code**.
- Dans le salon, l'hôte peut remplacer une place par un bot (*Humain -> Bot*), puis cliquer sur **Lancer la partie**.
- Si un joueur quitte en cours de partie, un bot reprend son équipe.

### En réseau direct (IP)
Onglet **Direct (IP)** : l'hôte choisit un port (7777 par défaut) et donne son adresse IP
(même réseau local, VPN type Tailscale/Radmin, ou port ouvert sur la box).

## Règles en bref

- 4 équipes, une par coin du plateau 14x14. Le roi est la pièce à protéger : roi mort = équipe éliminée.
- **Phase de préparation** : achète des pièces et des cartes de comportement avec ton or, place tes pièces
  dans ton coin, écris les règles de chaque pièce (l'ordre compte : la première règle applicable est exécutée).
  Les scripts des autres joueurs sont secrets.
- Chaque pièce a un nombre limité d'emplacements de règles, et ton équipe a un budget total de règles.
  Une règle qui ne s'exécute jamais est signalée en rouge avec un « ! ».
- **Phase de combat** : tout se joue en simultané, sans intervention.
- **Points** : selon le classement de la manche (4 / 3 / 2 / 1) + 2 points par roi tué.
  Le premier à atteindre le score cible (20 par défaut) et à avoir pris l'avantage gagne le match.
- Entre les manches, l'or est redistribué (un peu plus pour les joueurs en retard).


