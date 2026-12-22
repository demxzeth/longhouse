namespace Longhouse.Game;

/// <summary>
/// Shared RU &lt;-&gt; EN alias resolver for Medieval Dynasty building names and blueprint class names.
/// </summary>
public static class BuildingNameResolver
{
    private static readonly (string Canonical, string[] Aliases)[] BuildingAliases =
    [
        ("ResourceStorage", ["склад ресурсов", "ресурсный склад", "resource storage", "resourcestorage", "warehouse"]),
        ("FoodStorage", ["продовольственный склад", "склад еды", "пищевой склад", "food storage", "foodstorage", "granary", "амбар еды"]),
        ("HuntingLodge", ["охотничий домик", "охотничья хижина", "дом охотника", "hunting lodge", "huntinglodge", "hunter"]),
        ("ExcavationShed", ["раскопки", "землянка", "шахта камня", "excavation shed", "excavationshed", "excavation"]),
        ("SewingHut", ["швейная", "швейная мастерская", "портняжная", "sewing hut", "sewinghut", "tailor"]),
        ("HerbalistHut", ["травник", "хижина травника", "herbalist hut", "herbalisthut", "herbalist"]),
        ("FishingHut", ["рыбацкая", "рыбацкая хижина", "дом рыбака", "fishing hut", "fishinghut", "fisher"]),
        ("MarketStall", ["рынок", "лавка", "прилавок", "торговая лавка", "рыночный прилавок", "market stall", "marketstall", "market", "stall"]),
        ("BuildersHut", ["дом строителя", "хижина строителя", "builders hut", "buildershut", "builder"]),
        ("FarmShed", ["сарай фермера", "фермерский сарай", "farm shed", "farmshed"]),
        ("GooseHouse", ["гусятник", "goose house", "goosehouse"]),
        ("Woodshed", ["лесопилка", "хижина дровосека", "дровосек", "woodshed", "lumberjack"]),
        ("Kitchen", ["кухня", "kitchen"]),
        ("Smithy", ["кузница", "smithy", "forge", "blacksmith"]),
        ("Barn", ["амбар", "barn"]),
        ("Workshop", ["мастерская", "workshop"]),
        ("Tavern", ["таверна", "корчма", "трактир", "tavern", "inn"]),
        ("Well", ["колодец", "well"]),
        ("Stable", ["конюшня", "stable"]),
        ("Cowshed", ["коровник", "cowshed"]),
        ("Pigsty", ["свинарник", "pigsty"]),
        ("Henhouse", ["курятник", "henhouse", "chicken"]),
        ("Fold", ["овечник", "загон", "fold", "sheep"]),
        ("Apiary", ["пасека", "apiary"]),
        ("Windmill", ["мельница", "windmill", "mill"]),
        ("Mine", ["шахта", "рудник", "mine"]),
        ("House", ["дом", "жилой дом", "хижина", "house", "home"]),
        ("Storage", ["склад", "storage"])
    ];

    /// <summary>
    /// Resolves a user/LLM query (Russian or English) to canonical English building token(s).
    /// Returns the trimmed query itself if no alias matches.
    /// </summary>
    public static IReadOnlyList<string> ResolveCanonicalTokens(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return Array.Empty<string>();
        }

        string needle = query.Trim();
        var tokens = new List<string>(2);

        for (int i = 0; i < BuildingAliases.Length; i++)
        {
            var (canonical, aliases) = BuildingAliases[i];
            if (string.Equals(needle, canonical, StringComparison.OrdinalIgnoreCase)
                || needle.Contains(canonical, StringComparison.OrdinalIgnoreCase))
            {
                if (!tokens.Contains(canonical, StringComparer.OrdinalIgnoreCase))
                {
                    tokens.Add(canonical);
                }

                continue;
            }

            for (int j = 0; j < aliases.Length; j++)
            {
                string alias = aliases[j];
                if (needle.Contains(alias, StringComparison.OrdinalIgnoreCase))
                {
                    if (!tokens.Contains(canonical, StringComparer.OrdinalIgnoreCase))
                    {
                        tokens.Add(canonical);
                    }

                    break;
                }
            }
        }

        if (tokens.Count == 0)
        {
            tokens.Add(needle);
        }

        return tokens;
    }

    /// <summary>
    /// Returns <c>true</c> if <paramref name="buildingNameOrType"/> matches <paramref name="query"/>
    /// either directly or via the shared RU &lt;-&gt; EN Medieval Dynasty building alias table.
    /// </summary>
    public static bool MatchesQuery(string? buildingNameOrType, string? query)
    {
        if (string.IsNullOrWhiteSpace(buildingNameOrType) || string.IsNullOrWhiteSpace(query))
        {
            return false;
        }

        string target = buildingNameOrType.Trim();
        string needle = query.Trim();

        if (target.Contains(needle, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var canonicalTokens = ResolveCanonicalTokens(needle);
        for (int i = 0; i < canonicalTokens.Count; i++)
        {
            if (target.Contains(canonicalTokens[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns the first canonical English building name for <paramref name="query"/>,
    /// or <c>null</c> if no alias matched.
    /// </summary>
    public static string? TryResolveCanonicalName(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        string needle = query.Trim();
        for (int i = 0; i < BuildingAliases.Length; i++)
        {
            var (canonical, aliases) = BuildingAliases[i];
            if (needle.Contains(canonical, StringComparison.OrdinalIgnoreCase))
            {
                return canonical;
            }

            for (int j = 0; j < aliases.Length; j++)
            {
                if (needle.Contains(aliases[j], StringComparison.OrdinalIgnoreCase))
                {
                    return canonical;
                }
            }
        }

        return null;
    }
}
