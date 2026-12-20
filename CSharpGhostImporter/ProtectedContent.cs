using HtmlAgilityPack;

namespace wp2ghost
{
    // =============================================================================
    // ProtectedContent — passwortgeschützte Bereiche (WordPress-Plugin Passster).
    // WordPress liefert an der Stelle nur das Passwort-Formular; das Export-Plugin (ab 1.2.0,
    // mit Export-Schlüssel) zusätzlich den geschützten Inhalt. Das Formular wird entfernt, der
    // Inhalt kommt in Ghost ans Beitragsende hinter die Mitgliedersperre (nur für ein Tier).
    // =============================================================================
    public static class ProtectedContent
    {
        /// <summary>Trennt beim Abruf öffentlichen und geschützten Teil; übersteht die HTML-Konvertierung.</summary>
        public const string Marker = "<!--rbr-protected-->";

        /// <summary>Ghost-Mitgliedersperre (Paywall-Karte) im HTML-Import: alles danach sehen nur berechtigte Mitglieder.</summary>
        public const string Paywall = "<!--members-only-->";

        /// <summary>
        /// Interner Tag für Beiträge, die öffentlich sind und nur am Ende einen geschützten Bereich haben. Für Ghost sind sie
        /// „nur für ein Tier“; das Theme zeigt daran den öffentlichen Teil normal (ohne Unschärfe) und den passenden Hinweis.
        /// </summary>
        public const string Tag = "#geschuetzter-bereich";

        /// <summary>
        /// Entfernt die Passster-Formulare aus <paramref name="html"/> und hängt den geschützten Inhalt hinter
        /// <see cref="Marker"/> an. Liefert die Anzahl der Bereiche, deren Inhalt WordPress nicht geliefert hat.
        /// </summary>
        public static int Extract(ref string html, List<WpProtectedArea>? areas, out int formCount)
        {
            formCount = 0;
            if (!html.Contains("passster-form", StringComparison.OrdinalIgnoreCase)) return 0;

            var doc = new HtmlDocument();
            doc.LoadHtml(html);
            var forms = doc.DocumentNode.SelectNodes("//div[contains(concat(' ', normalize-space(@class), ' '), ' passster-form ')]");
            if (forms == null) return 0;

            var parts = new List<string>();
            int missing = 0;
            for (int i = 0; i < forms.Count; i++)
            {
                var form = forms[i];
                formCount++;

                // Eine kurze Überschrift direkt davor ("Privater Bereich:") gehört zum geschützten Teil
                string label = "";
                var previous = PreviousElement(form);
                if (previous != null && previous.Name == "p")
                {
                    string text = HtmlEntity.DeEntitize(previous.InnerText).Trim();
                    if (text.EndsWith(':') && text.Length <= 60)
                    {
                        label = previous.OuterHtml;
                        previous.Remove();
                    }
                }
                form.Remove();

                string? content = areas != null && i < areas.Count ? areas[i].Content : null;
                if (string.IsNullOrWhiteSpace(content))
                {
                    missing++;
                    continue;
                }
                parts.Add(label + content);
            }

            html = doc.DocumentNode.OuterHtml;
            if (parts.Count > 0)
                html += "\n" + Marker + "\n" + string.Join("\n", parts);
            return missing;
        }

        /// <summary>Teilt das konvertierte HTML wieder in öffentlichen und geschützten Teil.</summary>
        public static (string Public, string? Protected) Split(string html)
        {
            int index = html.IndexOf(Marker, StringComparison.Ordinal);
            if (index < 0) return (html, null);
            string rest = html[(index + Marker.Length)..].Trim();
            return (html[..index].TrimEnd(), rest.Length > 0 ? rest : null);
        }

        /// <summary>Hängt den geschützten Teil hinter der Mitgliedersperre ans Beitragsende (nach Kommentaren).</summary>
        public static string Append(string html, string? protectedHtml) =>
            string.IsNullOrWhiteSpace(protectedHtml) ? html : html.TrimEnd() + "\n" + Paywall + "\n" + protectedHtml;

        private static HtmlNode? PreviousElement(HtmlNode node)
        {
            for (var sibling = node.PreviousSibling; sibling != null; sibling = sibling.PreviousSibling)
            {
                if (sibling.NodeType == HtmlNodeType.Element) return sibling;
                if (sibling.NodeType == HtmlNodeType.Text && sibling.InnerText.Trim().Length > 0) return null;
            }
            return null;
        }
    }
}
