using System.Collections.Frozen;
using TypeWhisper.Core.Services.NumberNormalization;

namespace TypeWhisper.Core.Services;

/// <summary>
///     Spots edits that change a number, a date or an everyday word. Those pass a letter-similarity
///     check ("15" to "16", "Monday" to "Sunday", "now" to "not"), but as a permanent replacement
///     they would alter correct words in later dictations.
/// </summary>
public static class ChangeOfIntentWords
{
    private static readonly string[] s_numberLanguages = ["en", "de", "es"];

    // Words of English, German, Spanish and Russian, the UI languages that put spaces between words.
    // Only function words, numbers and calendar names: content words such as "bare" must stay correctable.
    private static readonly FrozenSet<string> s_words = string.Join(
            ' ',
            // English
            "monday tuesday wednesday thursday friday saturday sunday",
            "january february march april may june july august september october november december",
            "today tomorrow yesterday tonight",
            "a an the this that these those i you he she it we they me him her us them",
            "my your his its our their mine yours hers ours theirs who whom whose which what",
            "and or but nor so if than then because while though although",
            "of off in on at to too by for from with without into onto over under up down out",
            "about after before between through during until since",
            "am is are was were be been being do does did done has have had having",
            "can could will would shall should may might must",
            "no not now never always often yes here there where when why how",
            "all any both each few more most less least much many some such none only very just also",
            "fourth fifth sixth seventh eighth ninth tenth eleventh twelfth thirteenth fourteenth fifteenth",
            "sixteenth seventeenth eighteenth nineteenth twentieth thirtieth",
            "either neither first second third last next hundred thousand million billion trillion",
            // German
            "montag dienstag mittwoch donnerstag freitag samstag sonnabend sonntag",
            "januar februar märz april mai juni juli august september oktober november dezember",
            "heute morgen gestern abend",
            "der die das den dem des ein eine einen einem einer eines kein keine keinen keinem keiner",
            "ich du er sie es wir ihr mich dich sich uns euch mir dir ihm ihn ihnen",
            "mein meine dein deine sein seine ihre ihren ihrem unser unsere euer eure",
            "wer wen wem was welche welcher welches dies diese dieser dieses diesen diesem",
            "und oder aber sondern denn dann wenn weil dass ob als wie",
            "in im an am auf aus bei beim mit nach von vom vor zu zum zur für über unter um durch ohne gegen bis seit",
            "bin bist ist sind seid war waren wird werden wurde wurden hat habe haben hatte hatten",
            "kann können konnte könnte muss müssen musste soll sollen sollte will wollen wollte darf dürfen",
            "nicht nichts nie immer ja nein nun jetzt noch nur auch schon sehr hier da dort wo wann warum",
            "hundert tausend million millionen milliarde milliarden",
            "alle alles viel viele wenig wenige mehr weniger manche jede jeder jedes",
            // Spanish
            "lunes martes miércoles jueves viernes sábado domingo",
            "enero febrero marzo abril mayo junio julio agosto septiembre octubre noviembre diciembre",
            "hoy mañana ayer",
            "el la lo los las un una unos unas yo tú tu él ella ellos ellas usted ustedes nosotros",
            "me te se nos le les mi mis tus su sus nuestro nuestra este esta esto estos estas ese esa eso esos esas",
            "que qué quien quién cual cuál y e o u ni pero sino si sí porque como cómo cuando cuándo donde dónde",
            "de del a al en con sin por para sobre entre hasta desde hacia",
            "es son era eran fue fueron ser está están estaba estar hay ha han he había",
            "mil millón millones billón billones",
            "no nunca siempre ahora ya aquí allí muy más menos mucho muchos poco pocos todo todos toda todas",
            // Russian
            "понедельник понедельника вторник вторника среда среду среды четверг четверга",
            "пятница пятницу пятницы суббота субботу субботы воскресенье воскресенья",
            "январь января февраль февраля март марта апрель апреля май мая июнь июня",
            "июль июля август августа сентябрь сентября октябрь октября ноябрь ноября декабрь декабря",
            "понедельнику вторнику среде четвергу пятнице субботе воскресенью",
            "январю февралю марту апрелю маю июню июлю августу сентябрю октябрю ноябрю декабрю",
            "январе феврале марте апреле мае июне июле августе сентябре октябре ноябре декабре",
            "понедельником вторником средой четвергом пятницей субботой воскресеньем",
            "январём январем февралём февралем мартом апрелем маем июнем июлем августом",
            "сентябрём сентябрем октябрём октябрем ноябрём ноябрем декабрём декабрем",
            "сегодня завтра вчера",
            "ноль один одна одно два две три четыре пять шесть семь восемь девять десять",
            "одиннадцать двенадцать тринадцать четырнадцать пятнадцать шестнадцать семнадцать восемнадцать девятнадцать",
            "двадцать тридцать сорок пятьдесят шестьдесят семьдесят восемьдесят девяносто",
            "сто двести триста четыреста пятьсот шестьсот семьсот восемьсот девятьсот",
            "тысяча тысячи тысяч миллион миллиона миллионов миллиард миллиарда миллиардов",
            "я ты он она оно мы вы они меня тебя его её ее нас вас их мне тебе ему ей нам вам им",
            "мой моя моё мое мои твой твоя наш наша ваш ваша свой кто что это этот эта эти тот та то те",
            "и или но а да нет не ни если чтобы как когда где куда потому",
            "в во на с со к ко у о об от до из за под над по при про для без через между",
            "был была было были есть будет будут уже ещё еще только тоже очень там тут здесь сейчас всегда никогда",
            "все всё много мало больше меньше"
        )
        .Split(' ')
        .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    ///     Whether changing the single word <paramref name="original" /> to
    ///     <paramref name="replacement" /> says something else instead of fixing a recognition mistake.
    /// </summary>
    public static bool IsChangeOfIntent(string original, string replacement)
    {
        // Judged by the dictated word alone: rewriting "Monday" is wrong whatever it became, and a
        // half-typed "Sunda" must not be learned either.
        return s_words.Contains(original)
            || s_numberLanguages.Any(language => IsDigitsOnly(NumberWordNormalizer.Normalize(original, language)))
            || IsDigitsOnly(replacement)
            || ChangesDigits(original, replacement);
    }

    // "15th" to "16th" and "GPT4" to "GPT5", but not "GPT-40" to "GPT-4o" or "Quen" to "Qwen3".
    private static bool ChangesDigits(string original, string replacement)
    {
        var digits = Digits(original);
        return digits.Length > 0
            && !string.Equals(digits, Digits(replacement), StringComparison.Ordinal)
            && (char.IsDigit(original[0])
                || string.Equals(WithoutDigits(original), WithoutDigits(replacement), StringComparison.OrdinalIgnoreCase));
    }

    private static string Digits(string word) => string.Concat(word.Where(char.IsDigit));

    private static string WithoutDigits(string word) => string.Concat(word.Where(c => !char.IsDigit(c)));

    private static bool IsDigitsOnly(string word) => word.Length > 0 && word.All(char.IsDigit);
}
