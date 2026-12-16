# Rapport de Benchmark — Power Apps Natif vs Plug-in C# Dataverse

## 1. Contexte & Protocole
* **Objectif** : évaluer la pertinence, la fiabilité et la performance d'un plug-in serveur C# (`Custom API Dataverse` appelée en Power Fx) face aux fonctions natives de Power Apps.
* **Base de test** : table Dataverse `new_compteclient` contenant **13 000 lignes** (avec 3 villes supplémentaires — `Bordeaux`, `Toulouse`, `Nantes` — situées au-delà de la ligne 10 000).
* **Volume de mesures** : **70 exécutions chronométrées** en conditions réelles depuis Power Apps.

---

## 2. Tableau comparatif des résultats

| Scénario | Attendu réel | Power Apps Natif (1er appel / Cache) | Plug-in C# (Médiane / Min–Max) | Exactitude & Verdict |
| :--- | :--- | :--- | :--- | :--- |
| **1. Recherche ciblée > ligne 11k** *(`contains`)* | **15 lignes** | **15 / 15**<br>`171 ms` *(cache : `3 ms`)* | **15 / 15**<br>**`176 ms`** *(`119–239 ms`, n=7)* | **Égalité réseau** (~175 ms)<br>Avantage Natif en relecture grâce au cache (`3 ms`) |
| **2. Double filtre typé + Tri** *(Texte + Devise)* | **750 lignes** | **750 / 750**<br>`219 ms` *(cache : `16 ms`)* | **750 / 750**<br>**`287 ms`** *(`261–424 ms`, n=3)* | **Fluide des deux côtés** (< 0,3 s)<br>Avantage Natif en relecture (`16 ms`) |
| **3. Gros volume (> 10 000)** *(`StartsWith`)* | **12 976 lignes** | **Incomplet : 10 000 / 12 976**<br>`1 031 ms` *(cache : `176 ms`)* | **Complet : 12 976 / 12 976**<br>**`1 400 ms`** *(`834–1 970 ms`, n=24)* | **Plug-in indispensable**<br>Le Natif perd **2 976 lignes (-23 %)** au plafond de 10k |
| **4. Valeurs uniques (`Distinct`)** *(non délégable)* | **6 villes** | **Faux : 3 / 6 villes**<br>`972 ms` *(cache : `127 ms`)* | **Exact : 6 / 6 villes**<br>**`121 ms`** *(`97–449 ms`, n=15)* | **Plug-in 8x plus rapide ET juste**<br>Le Natif oublie `Bordeaux`, `Toulouse`, `Nantes` |
| **5. Regroupement (`GroupBy` + `Count` + `Sum`)** | **6 groupes**<br>**13 000 clients**<br>**CA = 2 950 950 000** | **Faux : 3 / 6 groupes**<br>**10 000 clients**<br>**CA = 2 491 859 100**<br>`2 018 ms` *(cache : `216 ms`)* | **Exact : 6 / 6 groupes**<br>**13 000 clients**<br>**CA = 2 950 950 000**<br>**`303 ms`** | **Plug-in 6,6x plus rapide ET exact**<br>Le Natif produit une **erreur de CA de -459 M (-15,6 %)** sans alerte |

---

## 3. Remarques & Enseignements clés

### 1. Sur les agrégations (`Distinct`, `GroupBy`, `Sum`), le Plug-in est à la fois juste ET beaucoup plus rapide
C'est le résultat le plus marquant du benchmark :
* Sur le **Test 4 (`Distinct`)**, le Plug-in répond en **`121 ms` (jusqu'à `97 ms`)** contre **`972 ms`** au 1er appel Natif (**8x plus rapide**, et même légèrement plus rapide que le cache JavaScript local du Natif à `127 ms` !).
* **Explication technique** : comme `Distinct` et `GroupBy` ne sont pas délégables en Power Apps, le Natif est forcé de télécharger **10 000 lignes brutes** dans le navigateur puis de les parcourir en JavaScript côté client. À l'inverse, le Plug-in fait exécuter le `GROUP BY` directement par le moteur SQL de Dataverse et ne transfère que **6 lignes** (~300 octets) sur le réseau.

### 2. Le danger majeur du Natif : la troncature silencieuse (résultats faux sans erreur)
* Sur les **Tests 3, 4 et 5**, Power Apps Natif **n'affiche aucune erreur à l'utilisateur final** :
  * Il coupe 2 976 clients sur le Test 3.
  * Il masque 3 villes entières (`Bordeaux`, `Toulouse`, `Nantes`) sur le Test 4.
  * Il affiche un chiffre d'affaires faux de **2,49 milliards au lieu de 2,95 milliards** (-459 millions, soit **15,6 % d'écart**) sur le Test 5.

### 3. À volume égal sur un appel réseau réel, le surcoût du Plug-in est négligeable
* Sur le **Test 1** (1er appel sans cache), le Natif met **`171 ms`** et le Plug-in **`176 ms`** (médiane) : passer par la Custom API C# n'ajoute quasiment aucune latence intrinsèque.
* Sur **12 976 lignes complètes** (Test 3, 24 mesures), le Plug-in reste très régulier autour de **`1,4 seconde`** (médiane `1 400 ms`, min `834 ms`) malgré 3 lots internes de 5 000 lignes côté serveur.

### 4. Règle d'architecture recommandée (le meilleur des deux mondes)
* **Utiliser Power Apps Natif** pour les lectures et filtres simples délégables (`=`, `>`, `StartsWith`, `in`) dont le résultat est garanti **< 10 000 lignes**, afin de profiter gratuitement de son cache mémoire (`3 à 18 ms`).
* **Utiliser le Plug-in C#** systématiquement pour :
  1. Les listes de valeurs uniques (**`Distinct`**) et tableaux de bord / statistiques (**`GroupBy`, `Count`, `Sum`, `Avg`**) sur grandes tables.
  2. Les extractions et traitements dépassant **10 000 lignes**.
  3. Les requêtes où la table est dynamique (paramètre) ou nécessitant des jointures complexes.
  *(Bonus : un cache léger en variable/collection Power Fx permet aussi de tomber à `~0 ms` en relecture côté Plug-in si souhaité.)*
