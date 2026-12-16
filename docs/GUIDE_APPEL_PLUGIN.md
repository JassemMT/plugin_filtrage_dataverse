# Guide rapide — Appeler le plug-in `test1_QueryDataverse` depuis Power Apps

> **Note syntaxe** : les exemples ci-dessous utilisent la syntaxe **Power Fx en français** (séparateur `;` dans les formules Power Apps).

---

## 1. Prérequis dans la Power App (1 seule fois par application)
Dans le panneau **Données** (à gauche) → **+ Ajouter des données** → chercher et ajouter **`Environnement`** (`Environment`).

*(Si la Custom API vient d'être créée ou modifiée, cliquer sur `...` à côté de `Environnement` → **Actualiser**.)*

---

## 2. Structure générale d'un appel

```powerfx
Set(
    varReponse;
    Environment.test1_QueryDataverse({
        TableName: "nom_logique_table";
        Columns: "colonne1,colonne2";
        FilterJson: JSON(Table(
            { field: "colonne1"; op: "contains"; value: "texte" }
        ));
        OrderBy: "colonne1 asc"
    })
)
```

### Paramètres d'entrée

| Paramètre | Obligatoire | Description | Exemple |
| :--- | :---: | :--- | :--- |
| `TableName` | **Oui** | Nom logique de la table Dataverse (toujours en **minuscules**) | `"new_clientvip"` |
| `Columns` | Non | Noms logiques des colonnes à récupérer, séparés par des **virgules `,`** *(si vide : renvoie toutes les colonnes)* | `"new_nomduclient,new_ville"` |
| `FilterJson` | Non | Filtre au format JSON *(recommandé : utiliser `JSON(...)`)* | Voir section 3 |
| `OrderBy` | Non | Colonne(s) de tri (`asc` ou `desc`), séparées par `,` | `"new_nomduclient asc"` ou `"total_ca desc"` |
| `AggregateJson` | Non | Mode **`DISTINCT` / `GROUP BY` / Agrégations** (`count`, `countdistinct`, `sum`, `avg`, `min`, `max`) côté serveur | Voir section 4 |

---

## 3. Construire `FilterJson` facilement

### Cas A — Un ou plusieurs filtres combinés en `ET` (`AND` par défaut)
Utiliser `JSON(Table(...))` : toutes les lignes de `Table(...)` doivent être vraies en même temps.

```powerfx
FilterJson: JSON(
    Table(
        { field: "new_ville"; op: "eq"; value: "Paris" };
        { field: "new_nomduclient"; op: "contains"; value: "VIP" }
    )
)
```

### Cas B — Plusieurs filtres combinés en `OU` (`OR`)
Envelopper `Table(...)` dans un objet avec `logic: "or"` :

```powerfx
FilterJson: JSON({
    logic: "or";
    conditions: Table(
        { field: "new_ville"; op: "eq"; value: "Paris" };
        { field: "new_ville"; op: "eq"; value: "Lyon" }
    )
})
```

### Cas C — Filtrer sur un nombre, un montant, une date, un booléen ou un GUID
Par défaut, `value` est traité comme du texte (`"string"`). Pour les autres types de colonnes Dataverse, ajouter `type` :

```powerfx
FilterJson: JSON(
    Table(
        { field: "new_chiffredaffaires"; op: "gt"; value: "200000"; type: "money" }
    )
)
```
Types supportés pour `type` :
* `"string"` *(par défaut)*
* `"int"` *(Nombre entier ou OptionSet/Choix)*
* `"decimal"` ou `"money"` *(Décimal / Devise)*
* `"bool"` *(Oui/Non : `"true"` ou `"false"`)*
* `"date"` *(Date ISO, ex. `"2026-12-15T00:00:00Z"`)*
* `"guid"` *(Identifiant unique / Lookup)*

### Liste de tous les opérateurs (`op`)

| `op` | Signification | Exemple de `value` |
| :--- | :--- | :--- |
| `"eq"` | Égal à (`=`) | `"Paris"` |
| `"ne"` | Différent de (`<>`) | `"Paris"` |
| `"gt"` | Strictement supérieur (`>`) | `"1000"` *(avec `type`)* |
| `"ge"` | Supérieur ou égal (`>=`) | `"1000"` *(avec `type`)* |
| `"lt"` | Strictement inférieur (`<`) | `"500"` *(avec `type`)* |
| `"le"` | Inférieur ou égal (`<=`) | `"500"` *(avec `type`)* |
| `"contains"` | Contient le texte (`%valeur%`) | `"VIP"` |
| `"startswith"` | Commence par | `"Client"` |
| `"endswith"` | Finit par | `"0010"` |
| `"in"` | Fait partie d'une liste (séparée par `,`) | `"Paris,Lyon"` |
| `"null"` | Est vide *(pas besoin de `value`)* | `""` |
| `"notnull"` | N'est pas vide *(pas besoin de `value`)* | `""` |

---

## 4. Mode `DISTINCT`, `GROUP BY` & Agrégations

Permet d'exécuter les calculs directement dans le moteur SQL de Dataverse et de ne renvoyer que le résumé léger (~300 ms sur 13 000+ lignes). Il suffit de passer `distinct`, `groupBy` ou `metrics` directement dans **`FilterJson`** (qui peut aussi inclure `conditions` en même temps !).

### A — `DISTINCT` (toutes les valeurs uniques d'une colonne)
```powerfx
Set(
    varVilles;
    Environment.test1_QueryDataverse({
        TableName: "new_compteclient";
        OrderBy: "new_villeduclient asc";
        FilterJson: JSON({
            distinct: "new_villeduclient"
        })
    })
)
```

### B — `GROUP BY` + Statistiques par groupe (`count`, `sum`, `avg`, `min`, `max`, `countdistinct`)
```powerfx
Set(
    varStatsVilles;
    Environment.test1_QueryDataverse({
        TableName: "new_compteclient";
        OrderBy: "total_ca desc";
        FilterJson: JSON({
            groupBy: "new_villeduclient";
            metrics: Table(
                { op: "count"; alias: "nb_clients" };
                { op: "sum"; field: "new_chiffredaffaires"; alias: "total_ca" };
                { op: "avg"; field: "new_chiffredaffaires"; alias: "ca_moyen" }
            )
        })
    })
)
```

### C — Total global avec filtre combiné (sans `groupBy`)
```powerfx
Set(
    varTotalParis;
    Environment.test1_QueryDataverse({
        TableName: "new_compteclient";
        FilterJson: JSON({
            conditions: Table({ field: "new_villeduclient"; op: "eq"; value: "Paris" });
            metrics: Table(
                { op: "count"; alias: "nb_clients" };
                { op: "sum"; field: "new_chiffredaffaires"; alias: "total_ca" }
            )
        })
    })
)
```
*(Astuce : quand tu n'as qu'un seul filtre standard sans agrégation, `FilterJson` accepte aussi directement `JSON({ field: ... })` sans `Table(...)` !)*

---

## 5. Lire la réponse dans Power Apps

L'appel renvoie un objet avec **3 propriétés** :
* `varReponse.TotalCount` *(Nombre)* : nombre de lignes renvoyées.
* `varReponse.MoreRecords` *(Booléen)* : `true` s'il reste d'autres résultats au-delà de la limite configurée.
* `varReponse.ResultJson` *(Texte)* : tableau JSON des lignes.

### Transformer `ResultJson` en collection pour une Galerie

```powerfx
ClearCollect(
    colClients;
    ForAll(
        Table(ParseJSON(varReponse.ResultJson));
        {
            Id: Text(ThisRecord.Value.id);
            Nom: Text(ThisRecord.Value.new_nomduclient);
            Ville: Text(ThisRecord.Value.new_ville);
            CA: Value(ThisRecord.Value.new_chiffredaffaires)
        }
    )
)
```

> **Bonus automatique du plug-in** :
> * Chaque ligne contient toujours `"id"` (le GUID Dataverse de l'enregistrement).
> * Pour une colonne **Choix (OptionSet)** `statut`, le plug-in ajoute automatiquement `statut_label` avec le texte lisible.
> * Pour une colonne **Recherche (Lookup)** `clientid`, le plug-in ajoute automatiquement `clientid_name` avec le nom de l'enregistrement lié.
