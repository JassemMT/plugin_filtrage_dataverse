# Suivi du projet — Plug-in de filtrage Dataverse pour Power Apps

## Objectif
Créer un plug-in Dataverse (Custom API en C#) appelé directement depuis Power Apps (Power Fx) afin de contourner la limite de délégation des 2 000 éléments : filtrage complexe côté serveur, récupération de résultats au-delà de 2 000 lignes, et agrégations.

---

## Feuille de route étape par étape

### ✅ Étape 1 — Socle technique & « Hello World » (Terminée)
- [x] Création d'une Solution Dataverse dédiée
- [x] Déclaration de la Custom API `test1_HelloWorld` (`Global`, `InputText` → `OutputText`)
- [x] Installation de l'environnement de dev (.NET SDK + Power Platform CLI `pac`)
- [x] Écriture et compilation du plug-in C# (`HelloWorldPlugin.cs` → `.nupkg`)
- [x] Déploiement dans Dataverse via le Plugin Registration Tool (`pac tool prt`)
- [x] Test réussi d'appel direct depuis Power Apps via `Environment.test1_HelloWorld(...)`

---

### ✅ Étape 2 — Plug-in générique de filtrage par paramètres simples (Terminée)
Objectif : permettre à Power Apps d'interroger n'importe quelle table Dataverse **sans écrire de FetchXML**, en passant des paramètres simples.

- [x] Créer la Custom API `test1_QueryDataverse` avec :
  - **Entrées** :
    - `TableName` (`String`, obligatoire) : nom logique de la table Dataverse (ex. `new_clientvip`, `account`)
    - `Columns` (`String`, optionnel) : colonnes à renvoyer séparées par des virgules (ex. `new_nomduclient,new_ville`)
    - `FilterJson` (`String`, optionnel) : critères de filtre en JSON construits proprement en Power Fx avec `JSON(Table({...}))`
    - `OrderBy` (`String`, optionnel) : tri (ex. `createdon desc`)
  - **Configuration pagination en haut du plug-in** (`ACTIVER_PAGINATION = false`, `TAILLE_PAGE = 500`, `NUMERO_PAGE_DEFAUT = 1`, `LIMITE_MAX_SECURITE = 10000`) : désactivée par défaut (le plug-in boucle côté serveur et renvoie tout), activable facilement ou transformable en paramètres d'entrée plus tard
  - **Sorties** :
    - `ResultJson` (`String`) : tableau JSON des enregistrements trouvés
    - `TotalCount` (`Integer`) : nombre d'enregistrements renvoyés
    - `MoreRecords` (`Boolean`) : indique s'il reste d'autres résultats au-delà de la page ou du garde-fou
- [x] Coder le plug-in C# (`QueryDataversePlugin.cs`) basé sur `QueryExpression` + boucle serveur sur `PagingCookie`
- [x] Exécuter systématiquement avec `serviceFactory.CreateOrganizationService(context.UserId)` pour respecter les rôles de sécurité Dataverse
- [x] Déployer et valider depuis Power Apps sur une table de 3 000 lignes (`donnees_test_3000.csv`) :
  - Test 1 (`contains` au-delà de la ligne 2000) : **10** résultats trouvés (lignes 2501–2510)
  - Test 2 (retour > 2 000 éléments en un appel) : **2 400** résultats renvoyés
- [x] Benchmark de performance sur **13 000 lignes** (`new_compteclient` / `donnees_test_13000.xlsx`, 2 mesures) :
  - **Cas 1** (`contains` au-delà de la ligne 11 000 → **15 lignes** renvoyées) : **`281 ms` / `313 ms`** *(Natif : `197 ms`, cache `5 ms`)*
  - **Cas 2** (double filtre texte + devise `money` + tri décroissant → **750 lignes** renvoyées) : **`853 ms` / `672 ms`** *(Natif : `553 ms`, cache `20 ms`)*
  - **Cas 3** (stress-test gros volume en 2 lots serveur `PagingCookie` → **6 499 lignes** renvoyées) : **`2 105 ms` / `3 668 ms`** *(Natif : `1 055 ms`, cache `115–139 ms`)*
  - **Cas 4 (> 10 000 résultats, `12 976` lignes)** : **Plug-in : `12 976 / 12 976` en `3 397 ms`** vs **Natif : bloqué à `10 000 / 12 976` (`1 664 ms`, 2 976 lignes perdues)**
  - **Constat clé de pertinence (Plug-in vs Natif)** : voir synthèse complète dans `RAPPORT_COMPARATIF.md`
    - Sur de simples `Filter` délégables (< 10 000 résultats) dans Dataverse, Power Apps natif suffit et profite d'un cache local très rapide.
    - Sur les volumes **> 10 000 résultats** ou les opérations **non délégables** comme `Distinct('Compte Client'; Ville)` (**`3` villes trouvées sur `6`** en natif), Power Apps natif tronque silencieusement les données. C'est là que le plug-in prend toute sa valeur.

---

### ✅ Étape 3 — `DISTINCT`, `GROUP BY` & Agrégations côté serveur (Terminée)
Objectif : calculer des statistiques et déduplications sur toute la base sans rapatrier les données brutes dans Power Apps.

- [x] Support de `distinct`, `groupBy` et `metrics` (`count`, `countdistinct`, `sum`, `avg`, `min`, `max`) directement dans `FilterJson` (et `AggregateJson`), évitant tout problème de cache de schéma Power Apps Studio
- [x] Génération automatique de requêtes FetchXML `aggregate="true"` exécutées directement par le moteur SQL de Dataverse (combinables avec les filtres `conditions` et le tri sur alias `OrderBy`)
- [x] Bonus : support du filtre unique sans `Table(...)` (`JSON({ field: ... })`)
- [x] Validation sur **13 000 lignes** (`new_compteclient`) : **`6` groupes exacts (`13 000` clients + somme `CA` triée par `total_ca desc`) calculés et renvoyés en `303 ms`** !

---

### 🚀 Étape 4 — Version avancée : mode FetchXML
Objectif : offrir un mode « expert » pour les requêtes impossibles à exprimer avec des filtres simples.

- [ ] Ajouter un paramètre `FetchXml` (`String`, optionnel) ou une Custom API dédiée `test1_ExecuteFetchXml`
- [ ] Cas couverts par FetchXML :
  - **Jointures multi-tables** (`<link-entity>`) : filtrer une table selon des colonnes d'une table liée (N:1, 1:N, N:N)
  - **Conditions imbriquées complexes** (`AND` dans `OR` dans `AND`)
  - **Agrégations natives Dataverse** (`aggregate="true"`, `groupby="true"`)
  - **Filtres temporels natifs** (`last-x-days`, `this-month`, `olderthan-x-months`, etc.)
- [ ] Construire et tester les requêtes visuellement avec **XrmToolBox > FetchXML Builder**
- [ ] Ajouter des garde-fous (taille max, timeout, validation de base du XML)

---

### 🌐 Étape 5 — Ouverture multi-bases (Long terme)
- Un plug-in Dataverse tourne en sandbox (appels HTTP/HTTPS uniquement, pas de driver SQL direct).
- Pour interroger d'autres bases (SQL Server, PostgreSQL, Oracle, SharePoint massif…) à terme :
  - **Option A** : API REST / OData appelée depuis le plug-in en HTTPS.
  - **Option B (recommandée pour multi-BDD)** : déployer une **Azure Function** (C#, Python ou Node.js) exposée à Power Apps via un **Connecteur personnalisé**.

---

## Limites techniques & règles de sécurité à garder en tête
1. **Sécurité** : toujours instancier `IOrganizationService` avec `context.UserId` (jamais `null` / `SYSTEM`) pour ne jamais contourner les permissions Dataverse.
2. **Timeout** : 2 minutes maximum pour un plug-in synchrone Dataverse.
3. **Mémoire client Power Apps** : même si le plug-in peut traiter 50 000+ lignes côté serveur, éviter de renvoyer des dizaines de milliers de lignes brutes en JSON vers le navigateur (privilégier le filtrage précis, la limitation des colonnes `Columns`, ou la pagination optionnelle).
4. **Licences** : Dataverse + Custom API nécessitent une licence Power Apps Premium.

---

## Aide-mémoire des commandes utiles
```powershell
# Compiler le projet et générer le .nupkg
dotnet build

# Ouvrir le Plugin Registration Tool (pour déployer / mettre à jour le .nupkg)
pac tool prt
```
