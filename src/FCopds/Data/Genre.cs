/*
 * This file is part of TinyOPDS server project
 * https://github.com/sensboston/tinyopds
 *
 * Copyright (c) 2013-2025 SeNSSoFT
 * SPDX-License-Identifier: MIT
 *
 * This module defines the Genre class (book genre)
 *
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace TinyOPDS.Data
{
    public class Genre
    {
        public string Tag { get; set; }
        public string Name { get; set; }
        public string Translation { get; set; }
        public List<Genre> Subgenres = new List<Genre>();
    }

    /// <summary>
    /// Нестандартные теги жанров, которые встречаются в книгах, -> теги справочника FB2.
    /// Встроенная таблица дополняется (и переопределяется) файлом genre-aliases.txt
    /// в папке данных программы. Формат файла: одна пара на строку "старый_тег=новый_тег",
    /// строки с # - комментарии. Регистр не важен.
    /// </summary>
    public static class GenreAliases
    {
        public const string FileName = "genre-aliases.txt";

        private static readonly object sync = new object();
        private static Dictionary<string, string> map;

        private static readonly string[,] Defaults =
        {
            { "upbringing_book", "family_parenting" },
            { "psy_social", "sci_psychology" },
            { "psy_personal", "sci_psychology" },
            { "psy_generic", "sci_psychology" },
            { "foreign_detective", "detective" },
            { "foreign_sf", "sf" },
            { "foreign_fantasy", "sf_fantasy" },
            { "foreign_adventure", "adventure" },
            { "foreign_contemporary", "prose_contemporary" },
            { "foreign_romance", "love_contemporary" },
            { "foreign_humor", "humor" },
            { "foreign_poetry", "poetry" },
            { "foreign_dramaturgy", "drama" },
            { "foreign_esoterics", "religion_esoterics" },
            { "foreign_business", "sci_business" },
            { "foreign_comp", "computers" },
            { "litrpg", "sf_litrpg" },
            { "comp_all", "computers" },
            { "thriller_mystery", "thriller" },
            { "unrecognised", "other" },
            { "unrecognized", "other" },
            { "fantasy", "sf_fantasy" },
            { "scifi", "sf" },
            { "sci_fi", "sf" },
            { "science_fiction", "sf" },
            { "horror", "sf_horror" },
            { "cooking", "home_cooking" },
            { "biography", "nonf_biography" },
            { "non_fiction", "nonfiction" },
            { "prose_modern", "prose_contemporary" },
            { "sociology_book", "sci_social_studies" },
            { "nonfiction_sociology", "sci_social_studies" },
            { "histor_military", "military_history" },
            { "music_dancing", "music" },
            { "psy_alassic", "sci_psychology" },
            { "psy_classic", "sci_psychology" },
            { "sf_writing", "fanfiction" },
            { "slash", "fanfiction" },
            { "deathfic", "fanfiction" },
            { "biogr_professionals", "nonf_biography" },
            { "maigret", "det_classic" },
            { "general", "other" },
            { "professional_law", "sci_juris" },
            { "nonfiction_philosophy", "sci_philosophy" },
            { "thriller_police", "det_police" },
            { "foreign_story", "story" },
            { "юмор", "humor" },
            { "журналы", "periodic" },
            { "novel", "roman" },
            { "geo_guide", "geo_guides" },
            { "travel_spec", "travel_notes" },
            { "travel_polar", "travel_notes" },
            { "f_fantasy", "sf_fantasy" },
            { "performance", "theatre" },
            { "chris_edu", "religion_christianity" },
            { "prose_teen", "ya" },
            { "beginning_authors", "network_literature" },
            { "samizdat", "network_literature" },
            { "sf_realrpg", "sf_litrpg" },
            // общие теги "раздел_all" -> корневой тег раздела
            { "nonf_all", "nonfiction" },
            { "prose_all", "prose" },
            { "humor_all", "humor" },
            { "sf_all", "sf" },
            { "det_all", "detective" },
            { "love_all", "love" },
            { "adv_all", "adventure" },
            { "child_all", "children" },
            { "sci_all", "science" },
            { "ref_all", "reference" },
            { "religion_all", "religion" },
            { "home_all", "home" },
            { "poetry_all", "poetry" },
            { "antique_all", "antique" },
            { "thriller_all", "thriller" },
            { "drama_all", "drama" },
            { "sf_history_avant", "sf_history" },
            { "health_alt_medicine", "sci_medicine_alternative" },
            { "sf-action", "sf_action" },
            { "rel_boddizm", "religion_budda" },
            { "city_fantasy", "sf_fantasy_city" },
            { "economics_ref", "sci_business" },
            { "sf_cyber_punk", "sf_cyberpunk" },
            { "teens_literature", "ya" },
            { "chris_pravoslavie", "religion_orthodoxy" },
            { "chris_orthodoxy", "religion_orthodoxy" },
            { "family_relations", "family" },
            { "love_fantasy", "romance_fantasy" },
            { "sci_economy", "economics" },
            { "biz_economics", "economics" },
            { "стёб", "steb" },
            { "стеб", "steb" },
            { "повседневность", "everyday" },
            { "ангст", "angst" },
            { "даркфик", "darkfic" },
            { "флафф", "fluff" },
            { "пародия", "parody" },
            { "кроссовер", "crossover" },
            { "драббл", "drabble" },
            { "сонгфик", "songfic" },
            { "гарем", "love_harem" },
            { "попаданец", "popadanec" },
            { "попаданцы", "popadanec" },
            { "18+", "adult" },
            { "экшн", "sf_action" },
            { "экшен", "sf_action" },
            { "экшн (action)", "sf_action" },
            { "драма", "drama" },
            { "боевое фэнтези", "combat_fantasy" },
            { "бытовое фэнтези", "everyday_fantasy" },
            { "тёмное фэнтези", "dark_fantasy" },
            { "темное фэнтези", "dark_fantasy" },
            { "темная фантастика", "dark_fantasy" },
            { "магические академии", "magic_school" },
            { "мифические существа", "sf_fantasy" },
            { "фантастические существа", "sf_fantasy" },
            { "женский роман", "love_contemporary" },
            { "женский/семейный роман", "love_contemporary" },
            { "дружба", "everyday" },
            { "романтика", "love_contemporary" },
            { "приключения", "adventure" },
            { "фэнтези", "sf_fantasy" },
            { "фентъзи", "sf_fantasy" },
            { "научная фантастика", "sf" },
            { "нф", "sf" },
            { "современная фантастика", "sf" },
            { "юмористическая фантастика", "sf_humor" },
            { "мистика", "sf_mystic" },
            { "комедия", "humor" },
            { "любовь", "love_contemporary" },
            { "секс", "love_erotica" },
            { "магия", "magician_book" },
            { "драконы", "dragon_fantasy" },
            { "вампиры", "vampire_book" },
            { "эльфы", "sf_fantasy" },
            { "оборотни", "paranormal" },
            { "ангелы и демоны", "paranormal" },
            { "демоны", "paranormal" },
            { "техномагия", "technomagic" },
            { "культивация", "cultivation" },
            { "реинкарнация", "popadanec" },
            { "уся (wuxia)", "wuxia" },
            { "антиутопия", "dystopia" },
            { "утопия", "sf_social" },
            { "фанфик", "fanfiction" },
            { "слэш и фэмслеш", "love_slash" },
            { "femslash", "love_femslash" },
            { "молодежная проза", "teen_prose" },
            { "молодёжная проза", "teen_prose" },
            { "азиатское фэнтези", "wuxia" },
            { "поезія", "poetry" },
            { "історія", "sci_history" },
            { "філософія", "sci_philosophy" },
            { "казки", "folk_tale" },
            { "общий", "other" },
            { "steampunk", "sf_stimpank" },
            { "dystopian", "dystopia" },
            { "slavic_fantasy", "russian_fantasy" },
            { "classic_fantasy", "sf_fantasy" },
            { "sr_fantasy", "sf_fantasy" },
            { "asian_fantasy", "wuxia" },
            { "sf_erotic", "sf_erotika" },
            { "sf_litrp", "sf_litrpg" },
            { "sf_love", "love_sf" },
            { "ronobe", "ranobe" },
            { "hurt/comfort", "hurt_comfort" },
            { "hurt", "hurt_comfort" },
            { "comfort", "hurt_comfort" },
            { "love_conremporary", "love_contemporary" },
            { "fiction", "prose" },
            { "boevaya_fantastika", "sf_action" },
            { "boevoe_fentezi", "combat_fantasy" },
            { "geroicheskoe_fentezi", "sf_heroic" },
            { "magicheskie_akademii", "magic_school" },
            { "liubovnoe_fentezi", "romance_fantasy" },
            { "lyubovno_fantasticheskiye", "romance_fantasy" },
            { "liubovnye_romany", "love_contemporary" },
            { "sovremennye_liubovnye_romany", "love_contemporary" },
            { "istoriceskie_liubovnye_romany", "love_history" },
            { "sovremennaia_proza", "prose_contemporary" },
            { "sovremennyye", "prose_contemporary" },
            { "sovremennye", "prose_contemporary" },
            { "istoriceskaia_proza", "prose_history" },
            { "istoricheskoe", "prose_history" },
            { "istoricheskie", "prose_history" },
            { "istoricheskiye", "prose_history" },
            { "istoricheskaya_literatura", "prose_history" },
            { "voennaia_literatura", "prose_military" },
            { "knigi_o_voyne", "prose_military" },
            { "voennye", "prose_military" },
            { "molodeznaia_literatura", "teen_prose" },
            { "molodezhnaya", "teen_prose" },
            { "dlya_podrostkov", "teen_prose" },
            { "detskaya_literatura", "children" },
            { "detskaia_literatura", "children" },
            { "detskaya_fantastika", "child_sf" },
            { "detskaia_fantastika", "child_sf" },
            { "detskie_skazki", "child_tale" },
            { "skazki", "folk_tale" },
            { "detakaya_proza", "child_prose" },
            { "detskaia_proza", "child_prose" },
            { "russkaya_literatura", "prose_rus_classic" },
            { "russkoe", "prose_rus_classic" },
            { "zarubezhnaya_klassika", "prose_classic" },
            { "klassicheskie", "prose_classic" },
            { "klassicheskaya_literatura_proza", "prose_classic" },
            { "prikliuceniia", "adventure" },
            { "priklyucheniya", "adventure" },
            { "priklucheniya", "adventure" },
            { "priklucheniya_knigi", "adventure" },
            { "boevik", "det_action" },
            { "boeviki", "det_action" },
            { "trillery", "thriller" },
            { "ostrosyuzhetnyye", "thriller" },
            { "uzhasy", "sf_horror" },
            { "uzasy_i_mistika", "sf_horror" },
            { "mistika", "sf_mystic" },
            { "fentezi", "sf_fantasy" },
            { "kiberpank", "sf_cyberpunk" },
            { "kosmicheskaya", "sf_space" },
            { "kosmiceskaia_fantastika", "sf_space" },
            { "gorodskoe", "sf_fantasy_city" },
            { "kulinariia", "home_cooking" },
            { "kulinariya", "home_cooking" },
            { "psixologiia", "sci_psychology" },
            { "psihologiya", "sci_psychology" },
            { "psihoterapiya", "sci_psychology" },
            { "obschaya_psihologiya", "sci_psychology" },
            { "samorazvitiye_lichnostny_rost", "razvitie_lichnosti" },
            { "samorazvitie", "razvitie_lichnosti" },
            { "biznes", "sci_business" },
            { "delovaia_literatura", "sci_business" },
            { "finansy", "sci_business" },
            { "kulturologiia", "sci_culture" },
            { "istoriia", "sci_history" },
            { "dom_i_semia", "home" },
            { "semeinye_otnoseniia", "family_parenting" },
            { "iumor", "humor" },
            { "yumor", "humor" },
            { "umoristicheskoe", "humor" },
            { "umoristicheskaya_proza", "humor_prose" },
            { "lubov", "love" },
            { "lyubovnoe", "love" },
            { "romany", "roman" },
            { "proza", "prose" },
            { "legkaya_proza", "prose_contemporary" },
            { "dokumentalnaia_literatura", "nonfiction" },
            { "naucnaia_fantastika", "sf" },
            { "si_fi", "sf" },
            { "nauchnaya", "science" },
            { "populyarno", "science" },
            { "socialnaya", "sf_social" },
            { "drakony", "dragon_fantasy" },
            { "volshebniki", "magician_book" },
            { "other_all", "other" },
            { "tech_all", "sci_tech" },
            { "sci_history_0", "sci_history" },
            { "sci_history_21", "sci_history" },
            { "ref_books", "reference" },
            { "hand_book", "reference" },
            { "child_people", "children" },
            { "child_nature", "children" },
            { "child_prose_history", "child_prose" },
            { "biogr_travel", "nonf_biography" },
            { "biogr_sports", "nonf_biography" },
            { "nonf_biography_military_figures", "nonf_biography" },
            { "nonf_biography_writers", "nonf_biography" },
            { "!not_finished", "non_finished" },
            { "sci_science", "science" },
            { "in_retelling", "other" },
            { "translation", "other" },
            { "rarity", "other" },
            { "20_vek", "sci_history" },
            { "korotkiye", "story" },
            { "geroicheskaya", "sf_heroic" },
            { "zarubezhnyye", "prose_contemporary" },
            { "ref_encyclopedia", "ref_encyc" },
            { "puteshestviyah", "travel_notes" },
            { "prakticheskaya_ezoterika", "religion_esoterics" },
            { "lubov_i_otnosheniya", "love_contemporary" },
            { "развод", "family_parenting" },
            { "измена", "love_contemporary" },
            { "войны", "prose_military" },
            { "игровые элементы", "sf_litrpg" },
            { "пиротехника", "sci_tech" },
        };

        private static Dictionary<string, string> Load()
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < Defaults.GetLength(0); i++)
                result[Defaults[i, 0]] = Defaults[i, 1];

            try
            {
                string path = Path.Combine(Utils.ServiceFilesLocation, FileName);
                if (File.Exists(path))
                {
                    foreach (string rawLine in File.ReadAllLines(path, Encoding.UTF8))
                    {
                        string line = rawLine.Trim();
                        if (line.Length == 0 || line[0] == '#') continue;
                        int eq = line.IndexOf('=');
                        if (eq <= 0 || eq == line.Length - 1) continue;
                        string from = line.Substring(0, eq).Trim().ToLowerInvariant();
                        string to = line.Substring(eq + 1).Trim().ToLowerInvariant();
                        if (from.Length > 0 && to.Length > 0) result[from] = to;
                    }
                    Log.WriteLine(LogLevel.Info, "GenreAliases: {0} aliases (including {1})", result.Count, FileName);
                }
            }
            catch (Exception ex)
            {
                Log.WriteLine(LogLevel.Warning, "GenreAliases: cannot read {0}: {1}", FileName, ex.Message);
            }
            return result;
        }

        private static readonly Dictionary<char, char> Homoglyphs = new Dictionary<char, char>
        {
            { '\u0430', 'a' }, { '\u0435', 'e' }, { '\u043E', 'o' }, { '\u0440', 'p' },
            { '\u0441', 'c' }, { '\u0443', 'y' }, { '\u0445', 'x' }, { '\u0456', 'i' },
            { '\u0410', 'A' }, { '\u0415', 'E' }, { '\u041E', 'O' }, { '\u0420', 'P' },
            { '\u0421', 'C' }, { '\u0425', 'X' }, { '\u0406', 'I' },
        };

        /// <summary>
        /// Приводит "грязный" тег к виду, пригодному для поиска: убирает невидимые символы и
        /// пробелы, достаёт тег из скобок ("Детективная фантастика(sf_detective"), заменяет
        /// кириллические двойники латинских букв ("sf_horrоr"). Регистр не меняется.
        /// </summary>
        public static string Clean(string tag)
        {
            if (string.IsNullOrEmpty(tag)) return "";

            var sb = new StringBuilder(tag.Length);
            foreach (char c in tag)
            {
                if (c < ' ' || c == '\u00A0' || (c >= '\u200B' && c <= '\u200F') || c == '\uFEFF') continue;
                sb.Append(c);
            }
            string s = sb.ToString().Trim();

            // тег внутри скобок: берём то, что после последней "("
            int open = s.LastIndexOf('(');
            if (open >= 0)
            {
                string inner = s.Substring(open + 1).Trim().TrimEnd(')').Trim();
                if (IsPlainTag(inner)) s = inner;
            }

            // кириллические двойники -> латиница, но только если получился ASCII-тег
            bool hasHomoglyph = false;
            foreach (char c in s) { if (Homoglyphs.ContainsKey(c)) { hasHomoglyph = true; break; } }
            if (hasHomoglyph)
            {
                var m = new StringBuilder(s.Length);
                foreach (char c in s) { char r; m.Append(Homoglyphs.TryGetValue(c, out r) ? r : c); }
                if (IsPlainTag(m.ToString())) s = m.ToString();
            }
            return s;
        }

        private static bool IsPlainTag(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            foreach (char c in s)
                if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-'))
                    return false;
            return true;
        }

        /// <summary>
        /// Нормализует отображаемое имя категории для поиска дубликатов (пробелы, дефисы, регистр).
        /// </summary>
        public static string NormalizeDisplayLabel(string label)
        {
            if (string.IsNullOrWhiteSpace(label)) return string.Empty;
            string s = label.Trim()
                .Replace('\u2011', '-')
                .Replace('\u2013', '-')
                .Replace('\u2014', '-')
                .Replace('\u00A0', ' ');
            while (s.Contains("  ")) s = s.Replace("  ", " ");
            return s.ToLowerInvariant();
        }

        /// <summary>
        /// Связывает дублирующийся тег с каноническим тегом в рантайме (при обнаружении одинакового названия).
        /// </summary>
        public static void RegisterAutoAlias(string sourceTag, string canonicalTag)
        {
            if (string.IsNullOrWhiteSpace(sourceTag) || string.IsNullOrWhiteSpace(canonicalTag)) return;
            string s = sourceTag.Trim();
            string c = canonicalTag.Trim();
            if (string.Equals(s, c, StringComparison.OrdinalIgnoreCase)) return;
            lock (sync)
            {
                if (map == null) map = Load();
                if (!map.ContainsKey(s)) map[s] = c;
            }
        }

        /// <summary>Возвращает тег справочника для нестандартного тега (если он известен).</summary>
        public static bool TryGet(string tag, out string target)
        {
            target = null;
            if (string.IsNullOrWhiteSpace(tag)) return false;
            if (map == null)
            {
                lock (sync)
                {
                    if (map == null) map = Load();
                }
            }
            return map.TryGetValue(tag.Trim(), out target);
        }
    }
}
