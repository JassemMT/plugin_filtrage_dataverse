# Code des 10 boutons de benchmark (5 Natif vs 5 Plug-in)

Chaque bouton mesure son temps d'exécution (`ms`) et ajoute automatiquement une ligne dans la collection partagée **`colBenchmark`** (`{ Test; Mode; TempsMs; Reponse }`).

> **Astuce pour copier-coller facilement le tableau final** :
> 1. Pose un contrôle **Entrée de texte** (Mode = `Multiligne`) et mets cette formule dans `Default` pour obtenir le tableau Markdown prêt à copier :
> ```powerfx
> "| Test | Mode | Temps (ms) | Réponse |" & Char(10) &
> "| :--- | :--- | :---: | :--- |" & Char(10) &
> Concat(
>     colBenchmark;
>     "| " & Test & " | " & Mode & " | " & TempsMs & " ms | " & Reponse & " |";
>     Char(10)
> )
> ```
> 2. *(Optionnel)* Un petit bouton **Réinitialiser** : `Clear(colBenchmark)`

---

## Test 1 — Recherche ciblée au-delà de la ligne 11 000 (`contains` `"ZONE_11000"`, attendu : `15`)

### Bouton Natif 1
```powerfx
Set(varDebut; Now());;
ClearCollect(
    colTmpNat1;
    Filter('Compte Client'; "ZONE_11000" in Description)
);;
Set(varMs; DateDiff(varDebut; Now(); TimeUnit.Milliseconds));;
Collect(
    colBenchmark;
    {
        Test: "1. Recherche >11k (contains)";
        Mode: "Natif";
        TempsMs: varMs;
        Reponse: CountRows(colTmpNat1) & " / 15 lignes"
    }
);;
Notify("Natif 1 : " & CountRows(colTmpNat1) & " / 15 en " & varMs & " ms"; NotificationType.Information)
```

### Bouton Plug-in 1
```powerfx
Set(varDebut; Now());;
Set(
    varTmpPlug1;
    Environment.test1_QueryDataverse({
        TableName: "new_compteclient";
        Columns: "new_nomduclient,new_villeduclient,new_descriptionducompte";
        FilterJson: JSON({ field: "new_descriptionducompte"; op: "contains"; value: "ZONE_11000" })
    })
);;
Set(varMs; DateDiff(varDebut; Now(); TimeUnit.Milliseconds));;
Collect(
    colBenchmark;
    {
        Test: "1. Recherche >11k (contains)";
        Mode: "Plug-in";
        TempsMs: varMs;
        Reponse: varTmpPlug1.TotalCount & " / 15 lignes"
    }
);;
Notify("Plug-in 1 : " & varTmpPlug1.TotalCount & " / 15 en " & varMs & " ms"; NotificationType.Information)
```

---

## Test 2 — Double filtre métier typé + Tri (`Lyon` ET `CA > 350 000`, attendu : `750`)

### Bouton Natif 2
```powerfx
Set(varDebut; Now());;
ClearCollect(
    colTmpNat2;
    Sort(
        Filter('Compte Client'; Ville = "Lyon" && ChiffreAffaires > 350000);
        ChiffreAffaires;
        SortOrder.Descending
    )
);;
Set(varMs; DateDiff(varDebut; Now(); TimeUnit.Milliseconds));;
Collect(
    colBenchmark;
    {
        Test: "2. Double filtre + tri";
        Mode: "Natif";
        TempsMs: varMs;
        Reponse: CountRows(colTmpNat2) & " / 750 lignes"
    }
);;
Notify("Natif 2 : " & CountRows(colTmpNat2) & " / 750 en " & varMs & " ms"; NotificationType.Information)
```

### Bouton Plug-in 2
```powerfx
Set(varDebut; Now());;
Set(
    varTmpPlug2;
    Environment.test1_QueryDataverse({
        TableName: "new_compteclient";
        Columns: "new_nomduclient,new_villeduclient,new_chiffredaffaires";
        FilterJson: JSON(
            Table(
                { field: "new_villeduclient"; op: "eq"; value: "Lyon" };
                { field: "new_chiffredaffaires"; op: "gt"; value: "350000"; type: "money" }
            )
        );
        OrderBy: "new_chiffredaffaires desc"
    })
);;
Set(varMs; DateDiff(varDebut; Now(); TimeUnit.Milliseconds));;
Collect(
    colBenchmark;
    {
        Test: "2. Double filtre + tri";
        Mode: "Plug-in";
        TempsMs: varMs;
        Reponse: varTmpPlug2.TotalCount & " / 750 lignes"
    }
);;
Notify("Plug-in 2 : " & varTmpPlug2.TotalCount & " / 750 en " & varMs & " ms"; NotificationType.Information)
```

---

## Test 3 — Volume > 10 000 lignes (`StartsWith "Client Standard"`, attendu : `12 976`)

### Bouton Natif 3
```powerfx
Set(varDebut; Now());;
ClearCollect(
    colTmpNat3;
    Filter('Compte Client'; StartsWith(Nom; "Client Standard"))
);;
Set(varMs; DateDiff(varDebut; Now(); TimeUnit.Milliseconds));;
Collect(
    colBenchmark;
    {
        Test: "3. Volume >10k";
        Mode: "Natif";
        TempsMs: varMs;
        Reponse: CountRows(colTmpNat3) & " / 12976 lignes"
    }
);;
Notify("Natif 3 : " & CountRows(colTmpNat3) & " / 12976 en " & varMs & " ms"; NotificationType.Information)
```

### Bouton Plug-in 3
```powerfx
Set(varDebut; Now());;
Set(
    varTmpPlug3;
    Environment.test1_QueryDataverse({
        TableName: "new_compteclient";
        Columns: "new_nomduclient";
        FilterJson: JSON({ field: "new_nomduclient"; op: "startswith"; value: "Client Standard" })
    })
);;
Set(varMs; DateDiff(varDebut; Now(); TimeUnit.Milliseconds));;
Collect(
    colBenchmark;
    {
        Test: "3. Volume >10k";
        Mode: "Plug-in";
        TempsMs: varMs;
        Reponse: varTmpPlug3.TotalCount & " / 12976 lignes"
    }
);;
Notify("Plug-in 3 : " & varTmpPlug3.TotalCount & " / 12976 en " & varMs & " ms"; NotificationType.Information)
```

---

## Test 4 — `DISTINCT` sur les villes (non délégable en natif, attendu : `6` villes)

### Bouton Natif 4
```powerfx
Set(varDebut; Now());;
ClearCollect(
    colTmpNat4;
    Distinct('Compte Client'; Ville)
);;
Set(varMs; DateDiff(varDebut; Now(); TimeUnit.Milliseconds));;
Collect(
    colBenchmark;
    {
        Test: "4. Distinct Villes";
        Mode: "Natif";
        TempsMs: varMs;
        Reponse: CountRows(colTmpNat4) & " / 6 (" & Concat(colTmpNat4; Value; ", ") & ")"
    }
);;
Notify("Natif 4 : " & CountRows(colTmpNat4) & " / 6 villes en " & varMs & " ms"; NotificationType.Information)
```

### Bouton Plug-in 4
```powerfx
Set(varDebut; Now());;
Set(
    varTmpPlug4;
    Environment.test1_QueryDataverse({
        TableName: "new_compteclient";
        OrderBy: "new_villeduclient asc";
        FilterJson: JSON({ distinct: "new_villeduclient" })
    })
);;
ClearCollect(
    colTmpPlug4;
    ForAll(
        Table(ParseJSON(varTmpPlug4.ResultJson));
        Text(ThisRecord.Value.new_villeduclient)
    )
);;
Set(varMs; DateDiff(varDebut; Now(); TimeUnit.Milliseconds));;
Collect(
    colBenchmark;
    {
        Test: "4. Distinct Villes";
        Mode: "Plug-in";
        TempsMs: varMs;
        Reponse: varTmpPlug4.TotalCount & " / 6 (" & Concat(colTmpPlug4; Value; ", ") & ")"
    }
);;
Notify("Plug-in 4 : " & varTmpPlug4.TotalCount & " / 6 villes en " & varMs & " ms"; NotificationType.Information)
```

---

## Test 5 — `GROUP BY` Ville + `COUNT` + `SUM(CA)` (non délégable en natif, attendu : `6` groupes / `13 000` clients)

### Bouton Natif 5
```powerfx
Set(varDebut; Now());;
ClearCollect(
    colTmpNat5;
    GroupBy('Compte Client'; Ville; Lignes)
);;
Set(varMs; DateDiff(varDebut; Now(); TimeUnit.Milliseconds));;
Set(varClientsNat5; Sum(colTmpNat5; CountRows(Lignes)));;
Set(varCaNat5; Sum(colTmpNat5; Sum(Lignes; ChiffreAffaires)));;
Collect(
    colBenchmark;
    {
        Test: "5. GroupBy + Count + Sum";
        Mode: "Natif";
        TempsMs: varMs;
        Reponse: CountRows(colTmpNat5) & " / 6 groupes | " & varClientsNat5 & " / 13000 clients | CA=" & Text(varCaNat5; "# ##0")
    }
);;
Notify("Natif 5 : " & CountRows(colTmpNat5) & " groupes (" & varClientsNat5 & " clients) en " & varMs & " ms"; NotificationType.Information)
```

### Bouton Plug-in 5
```powerfx
Set(varDebut; Now());;
Set(
    varTmpPlug5;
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
);;
ClearCollect(
    colTmpPlug5;
    ForAll(
        Table(ParseJSON(varTmpPlug5.ResultJson));
        {
            Ville: Text(ThisRecord.Value.new_villeduclient);
            NbClients: Value(ThisRecord.Value.nb_clients);
            TotalCA: Value(ThisRecord.Value.total_ca)
        }
    )
);;
Set(varMs; DateDiff(varDebut; Now(); TimeUnit.Milliseconds));;
Set(varClientsPlug5; Sum(colTmpPlug5; NbClients));;
Set(varCaPlug5; Sum(colTmpPlug5; TotalCA));;
Collect(
    colBenchmark;
    {
        Test: "5. GroupBy + Count + Sum";
        Mode: "Plug-in";
        TempsMs: varMs;
        Reponse: varTmpPlug5.TotalCount & " / 6 groupes | " & varClientsPlug5 & " / 13000 clients | CA=" & Text(varCaPlug5; "# ##0")
    }
);;
Notify("Plug-in 5 : " & varTmpPlug5.TotalCount & " groupes (" & varClientsPlug5 & " clients) en " & varMs & " ms"; NotificationType.Information)
```
