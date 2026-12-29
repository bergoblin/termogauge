using System;
using System.Collections.Generic;
using System.Globalization;

namespace TermoGauge
{
    /// <summary>
    /// Translates the few texts outside the page: the tray menu and notifications. The page translates its own in ui/i18n.js.
    /// The code is written in English, and the English text is the key.
    /// </summary>
    public static class Texts
    {
        public static readonly string[] Languages = { "en", "es", "pt" };
        private static readonly Dictionary<string, string[]> Known = new Dictionary<string, string[]>
        {
            { "Open TermoGauge", new[] { "Abrir TermoGauge", "Abrir o TermoGauge" } },
            { "All lights off", new[] { "Apagar todas las luces", "Apagar todas as luzes" } },
            { "Exit", new[] { "Salir", "Sair" } },
            { "Default", new[] { "Predeterminado", "Padrão" } }, { "Silent", new[] { "Silencioso", "Silencioso" } },
            { "Gaming", new[] { "Juegos", "Jogos" } }, { "Night", new[] { "Noche", "Noite" } },
            { "TermoGauge is still running", new[] { "TermoGauge sigue abierto", "O TermoGauge continua aberto" } },
            { "It keeps your fans and lights under control from here. Right-click this icon to exit.", new[] { "Desde aquí sigue controlando tus ventiladores y luces. Haz clic derecho en este icono para salir.", "Daqui ele continua controlando suas ventoinhas e luzes. Clique com o botão direito neste ícone para sair." } },
        };

        /// <summary>The language of Windows if the app speaks it, and English otherwise.</summary>
        public static string FromWindows()
        {
            string two = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            return Array.IndexOf(Languages, two) >= 0 ? two : "en";
        }

        public static string Say(string text, string language)
        {
            string[] others;
            int at = Array.IndexOf(Languages, language);
            return at > 0 && Known.TryGetValue(text, out others) ? others[at - 1] : text;
        }
    }
}
