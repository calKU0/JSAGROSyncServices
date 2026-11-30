-- Jednorazowe przywrócenie powiązań Rolmar podmienionych 26.11 przez weryfikację w wersji sprzed poprawki rankingu.
-- Stary produkt z katalogu miał nasz EAN (jako jedyny) i stał w kategorii narzędzi; nowy to duplikat z naszym
-- indeksem WM..., bez EAN-u, zwykle w kategorii 252435. Poprawione reguły zostawiają stary produkt.
--
-- Co robi: przywraca stary AllegroId i kategorię, zdejmuje stary produkt z listy odrzuconych i dopisuje do niej
-- duplikat - dzięki temu przy najbliższej aktualizacji oferta sama wróci ze starego duplikatu na właściwy produkt.
-- Zmienia tylko produkty, które nadal stoją na duplikacie. Uruchamiać po wdrożeniu poprawki (inaczej stara wersja
-- weryfikacji podmieni je ponownie). Najpierw uruchom samą sekcję PODGLĄD.

DECLARE @fix TABLE (Code NVARCHAR(100) NOT NULL, OldId NVARCHAR(255) NOT NULL, NewId NVARCHAR(255) NOT NULL, OldCategory INT NOT NULL);

INSERT INTO @fix (Code, OldId, NewId, OldCategory) VALUES
('WMN138', '6a6bfd6a-3f59-46ce-838f-8fc59b523363', '7e3f8d34-4340-4948-bc1f-540762ff0907', 321505),
('WMN038', '851dcb57-e975-4f77-b4ae-ab5035b49859', '377922ea-d318-472f-b19d-8d1c5813bbf4', 321505),
('WMN039', 'a83b327c-24b7-43bb-8317-bfefc7f852c2', 'b1aa0c87-8b22-4bb3-b3ca-f42a1bc8d3fc', 321505),
('WMU100', '27bd6c19-9dbf-4fb7-86d3-ccc3b3318b5e', 'a6727611-550e-43ed-90a2-a1b1835a780f', 321505),
('WMK045', '8fad3f2a-6f34-41ef-9310-6d0c653aa486', '38780fc7-eb17-4344-924d-e42754a4fa85', 321505),
('WMK046', 'af7adbb4-be75-4fa9-8839-f0cdf09736a6', 'e4bf8619-8f05-445e-9fdc-6ffd0dedba26', 321505),
('WMK055', '653cf688-1e6d-4665-8b9a-2e3081cbbcb3', '8ba99213-784f-4302-9a65-499ceb276e30', 321505),
('WMK057', '955bce95-7a35-4242-8733-8209055149fd', '044f6826-db32-4f10-ac50-b633884e5a3d', 321505),
('WMZ020', 'e736686a-2646-4cfc-952c-bcfc6e352cdb', '2a123054-759d-450e-be14-02fa7f5d3cf9', 321505);

-- ============================================================ PODGLĄD
SELECT p.Id, p.Code, p.AllegroId AS CurrentId, f.OldId AS RestoreTo, p.DefaultAllegroCategory, f.OldCategory, p.RejectedAllegroIds,
       CASE WHEN p.AllegroId = f.NewId THEN 'do przywrócenia' ELSE 'pominięty - stoi na czymś innym' END AS Akcja
FROM dbo.RolmarProducts p
JOIN @fix f ON f.Code = p.Code AND p.IntegrationCompany = 1;

-- ============================================================ ZMIANA
BEGIN TRANSACTION;

UPDATE p
SET AllegroId = f.OldId,
    DefaultAllegroCategory = f.OldCategory,
    ParametersCheckedAt = CASE WHEN p.DefaultAllegroCategory = f.OldCategory THEN p.ParametersCheckedAt ELSE NULL END,
    AllegroIdVerifiedAt = NULL,
    RejectedAllegroIds = (
        SELECT STRING_AGG(x.Id, ',')
        FROM (
            SELECT LTRIM(RTRIM(s.[value])) AS Id
            FROM STRING_SPLIT(ISNULL(p.RejectedAllegroIds, ''), ',') s
            WHERE LTRIM(RTRIM(s.[value])) NOT IN ('', f.OldId, f.NewId)
            UNION ALL
            SELECT f.NewId
        ) x)
FROM dbo.RolmarProducts p
JOIN @fix f ON f.Code = p.Code AND p.IntegrationCompany = 1
WHERE p.AllegroId = f.NewId;

SELECT @@ROWCOUNT AS Przywrocone;

-- Sprawdź wynik i zatwierdź: COMMIT;  albo wycofaj: ROLLBACK;
