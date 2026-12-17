# Plug-in Dataverse de requêtage & d'agrégation pour Power Apps

Plug-in serveur C# (`Custom API Dataverse`) appelé directement en **Power Fx** pour dépasser le plafond de **10 000 lignes** de Power Apps et exécuter côté SQL les opérations **non délégables** (`Distinct`, `GroupBy`, `Count`, `Sum`, `Avg`, `Min`, `Max`), tout en respectant les permissions de l'utilisateur courant (`context.UserId`).

Voir les mesures réelles (70 tirs sur 13 000 lignes) dans [docs/RAPPORT_COMPARATIF.md](docs/RAPPORT_COMPARATIF.md) et les formules de test dans [docs/BENCHMARK_BOUTONS.md](docs/BENCHMARK_BOUTONS.md).

---

## 1. Structure du dépôt

* `QueryDataversePlugin.cs` — Plug-in principal (100 % objets C# du SDK Dataverse : `QueryExpression`, `XrmAttributeExpression`, boucle serveur `PagingCookie` > 10k lignes). *(Une variante FetchXML est conservée sur la branche `fetchxml`.)*
* `PluginFiltrageDataverse.csproj` — Configuration .NET Framework 4.6.2 générant le package `.nupkg`.
* `docs/RAPPORT_COMPARATIF.md` — Synthèse du benchmark Power Apps Natif vs Plug-in C#.
* `docs/BENCHMARK_BOUTONS.md` — Les 10 formules Power Fx permettant de rejouer le benchmark.
* `other/donnees_test_13000.xlsx` — Jeu de données de test (13 000 lignes, 6 villes dont 3 situées après la ligne 10 000).
* `other/HelloWorldPlugin.cs` — Plug-in POC initial (conservé pour la compatibilité du package dans Dataverse).

---

## 2. Compilation & Déploiement

```powershell
# Compiler et générer bin\Release\PluginFiltrageDataverse.1.1.0.nupkg
dotnet build -c Release

# Ouvrir le Plugin Registration Tool pour importer / mettre à jour (Update) le .nupkg
pac tool prt
```

### Contrat de la Custom API (`test1_QueryDataverse`, liaison `Global`)
* **Entrées (`Chaîne`)** : `TableName` *(requis)*, `Columns`, `FilterJson`, `OrderBy`, `AggregateJson` *(tous facultatifs)*.
* **Sorties** : `ResultJson` (`Chaîne`), `TotalCount` (`Entier`), `MoreRecords` (`Booléen`).
* **Dans Power Apps** : panneau *Données* → *+ Ajouter des données* → **`Environnement`**.

---

## 3. Guide d'appel Power Fx (syntaxe française)

### A. Filtrage standard (1 ou plusieurs critères, > 10 000 lignes)

```powerfx
// 1 seul filtre (format court)
Set(
    varRep;
    Environment.test1_QueryDataverse({
        TableName: "new_compteclient";
        Columns: "new_nomduclient,new_villeduclient";
        FilterJson: JSON({ field: "new_nomduclient"; op: "startswith"; value: "Client Standard" });
        OrderBy: "new_nomduclient asc"
    })
)

// Plusieurs filtres combinés en ET (par défaut) ou en OU (logic: "or")
FilterJson: JSON({
    logic: "and";
    conditions: Table(
        { field: "new_villeduclient"; op: "eq"; value: "Lyon" };
        { field: "new_chiffredaffaires"; op: "gt"; value: "350000"; type: "money" }
    )
})
```

**Opérateurs (`op`)** : `eq` (`=`), `ne` (`<>`), `gt` (`>`), `ge` (`>=`), `lt` (`<`), `le` (`<=`), `contains`, `startswith`, `endswith`, `in` *(valeurs séparées par `,`)*, `null`, `notnull`.
**Types (`type`)** : `"string"` *(défaut)*, `"int"`, `"decimal"` / `"money"`, `"bool"`, `"date"`, `"guid"`.

### B. `DISTINCT`, `GROUP BY` & Agrégations SQL (`count`, `countdistinct`, `sum`, `avg`, `min`, `max`)

```powerfx
// Valeurs uniques sur toute la table
Set(
    varVilles;
    Environment.test1_QueryDataverse({
        TableName: "new_compteclient";
        OrderBy: "new_villeduclient asc";
        FilterJson: JSON({ distinct: "new_villeduclient" })
    })
)

// Regroupement + statistiques (combinable avec "conditions" pour filtrer avant d'agréger)
Set(
    varStats;
    Environment.test1_QueryDataverse({
        TableName: "new_compteclient";
        OrderBy: "total_ca desc";
        FilterJson: JSON({
            groupBy: "new_villeduclient";
            metrics: Table(
                { op: "count"; alias: "nb_clients" };
                { op: "sum"; field: "new_chiffredaffaires"; alias: "total_ca" }
            )
        })
    })
)
```

### C. Lecture du résultat JSON dans une collection / Galerie

```powerfx
ClearCollect(
    colResultats;
    ForAll(
        Table(ParseJSON(varRep.ResultJson));
        {
            Id: Text(ThisRecord.Value.id);
            Nom: Text(ThisRecord.Value.new_nomduclient);
            Ville: Text(ThisRecord.Value.new_villeduclient)
        }
    )
)
```
*(Bonus automatique dans `ResultJson` : ajout de `<colonne>_label` pour les Choix/OptionSet et `<colonne>_name` pour les Lookups.)*

---

## 4. Pistes d'évolution
* **Mode FetchXML brut** : passer directement un `<fetch>` pour supporter les jointures multi-tables (`<link-entity>`).
* **Pagination dynamique** : exposer `page` / `pageSize` dans `FilterJson` (actuellement configurables en constantes en haut de `QueryDataversePlugin.cs`).
* **Sources externes (SharePoint / SQL)** : via Dataflow vers Dataverse (sans admin IT) ou Azure Function + Connecteur personnalisé (avec App Registration Entra ID).
