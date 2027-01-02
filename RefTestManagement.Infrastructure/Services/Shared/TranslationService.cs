namespace Handball.Belgium.RefTestManagement.Infrastructure.Services;

public class TranslationService : ITranslationService
{
    // Cache translation dictionaries (allocated once)
    private readonly Dictionary<string, Dictionary<string, string>> _emailInvitationTranslations =
        WithWindowLabels(InitializeEmailInvitationTranslations());
    private readonly Dictionary<string, Dictionary<string, string>> _emailResultsTranslations =
        WithScoringLabels(InitializeEmailResultsTranslations());
    private readonly Dictionary<string, Dictionary<string, string>> _emailReportTranslations = InitializeEmailReportTranslations();
    private readonly Dictionary<string, Dictionary<string, string>> _emailApprovalNotificationTranslations =
        WithWindowLabels(InitializeEmailApprovalNotificationTranslations());
    private readonly Dictionary<string, Dictionary<string, string>> _emailApprovalApprovedTranslations =
        WithWindowLabels(InitializeEmailApprovalApprovedTranslations());
    private readonly Dictionary<string, Dictionary<string, string>> _emailApprovalRejectedTranslations =
        WithWindowLabels(InitializeEmailApprovalRejectedTranslations());
    private readonly Dictionary<string, Dictionary<string, string>> _emailPersonalDataExportVerificationTranslations = InitializeEmailPersonalDataExportVerificationTranslations();
    private readonly Dictionary<string, Dictionary<string, string>> _emailPersonalDataExportDeliveryTranslations = InitializeEmailPersonalDataExportDeliveryTranslations();
    private readonly Dictionary<string, Dictionary<string, string>> _emailPrivacyWithdrawalVerificationTranslations = InitializeEmailPrivacyWithdrawalVerificationTranslations();
    private readonly Dictionary<string, Dictionary<string, string>> _pdfResultsTranslations =
        WithScoringLabels(InitializePdfResultsTranslations());
    private readonly Dictionary<string, Dictionary<string, string>> _pdfPersonalDataExportTranslations =
        WithScoringLabels(WithWindowLabels(InitializePdfPersonalDataExportTranslations()));
    private readonly Dictionary<string, Dictionary<string, string>> _pdfReportTranslations =
        WithScoringLabels(InitializePdfReportTranslations());
    private readonly Dictionary<string, Dictionary<string, string>> _reportColumnTranslations =
        WithScoringLabels(InitializeReportColumnTranslations());
    private readonly Dictionary<string, string> _languageDisplayNames = InitializeLanguageDisplayNames();

    public IReadOnlyDictionary<string, string> GetEmailInvitationTranslations(string language)
    {
        return _emailInvitationTranslations.TryGetValue(language, out var translations)
            ? translations
            : _emailInvitationTranslations["en"];
    }

    public IReadOnlyDictionary<string, string> GetEmailResultsTranslations(string language)
    {
        return _emailResultsTranslations.TryGetValue(language, out var translations)
            ? translations
            : _emailResultsTranslations["en"];
    }

    public IReadOnlyDictionary<string, string> GetEmailReportTranslations(string language)
    {
        return _emailReportTranslations.TryGetValue(language, out var translations)
            ? translations
            : _emailReportTranslations["en"];
    }

    public IReadOnlyDictionary<string, string> GetEmailApprovalDecisionTranslations(string language, bool isApproved)
    {
        var dict = isApproved ? _emailApprovalApprovedTranslations : _emailApprovalRejectedTranslations;
        return dict.TryGetValue(language, out var translations) ? translations : dict["en"];
    }

    public IReadOnlyDictionary<string, string> GetEmailApprovalNotificationTranslations(string language)
    {
        return _emailApprovalNotificationTranslations.TryGetValue(language, out var translations)
            ? translations
            : _emailApprovalNotificationTranslations["en"];
    }

    public IReadOnlyDictionary<string, string> GetEmailPersonalDataExportVerificationTranslations(string language)
    {
        return _emailPersonalDataExportVerificationTranslations.TryGetValue(language, out var translations)
            ? translations
            : _emailPersonalDataExportVerificationTranslations["en"];
    }

    public IReadOnlyDictionary<string, string> GetEmailPersonalDataExportDeliveryTranslations(string language)
    {
        return _emailPersonalDataExportDeliveryTranslations.TryGetValue(language, out var translations)
            ? translations
            : _emailPersonalDataExportDeliveryTranslations["en"];
    }

    public IReadOnlyDictionary<string, string> GetEmailPrivacyWithdrawalVerificationTranslations(string language)
    {
        return _emailPrivacyWithdrawalVerificationTranslations.TryGetValue(language, out var translations)
            ? translations
            : _emailPrivacyWithdrawalVerificationTranslations["en"];
    }

    public IReadOnlyDictionary<string, string> GetPdfResultsTranslations(string language)
    {
        return _pdfResultsTranslations.TryGetValue(language, out var translations)
            ? translations
            : _pdfResultsTranslations["en"];
    }

    public IReadOnlyDictionary<string, string> GetPdfPersonalDataExportTranslations(string language)
    {
        return _pdfPersonalDataExportTranslations.TryGetValue(language, out var translations)
            ? translations
            : _pdfPersonalDataExportTranslations["en"];
    }

    public IReadOnlyDictionary<string, string> GetPdfReportTranslations(string language)
    {
        return _pdfReportTranslations.TryGetValue(language, out var translations)
            ? translations
            : _pdfReportTranslations["en"];
    }

    public IReadOnlyDictionary<string, string> GetReportColumnTranslations(string language)
    {
        return _reportColumnTranslations.TryGetValue(language, out var translations)
            ? translations
            : _reportColumnTranslations["en"];
    }

    public string GetLanguageDisplayName(string languageCode)
    {
        return _languageDisplayNames.TryGetValue(languageCode, out var displayName)
            ? displayName
            : languageCode.ToUpperInvariant();
    }

    public string GetValidityText(string language, TimeSpan expiration)
    {
        var totalHours = (int)expiration.TotalHours;
        var totalDays = (int)expiration.TotalDays;

        return language switch
        {
            "en" => totalHours < 24
                ? $"⏰ This RefTest is valid for {totalHours} {(totalHours == 1 ? "hour" : "hours")}"
                : $"⏰ This RefTest is valid for {totalDays} {(totalDays == 1 ? "day" : "days")}",
            "nl" => totalHours < 24
                ? $"⏰ Deze RefTest is {totalHours} {(totalHours == 1 ? "uur" : "uren")} geldig"
                : $"⏰ Deze RefTest is {totalDays} {(totalDays == 1 ? "dag" : "dagen")} geldig",
            "fr" => totalHours < 24
                ? $"⏰ Ce RefTest est valide pendant {totalHours} {(totalHours <= 1 ? "heure" : "heures")}"
                : $"⏰ Ce RefTest est valide pendant {totalDays} {(totalDays <= 1 ? "jour" : "jours")}",
            "de" => totalHours < 24
                ? $"⏰ Dieser RefTest ist {totalHours} {(totalHours == 1 ? "Stunde" : "Stunden")} lang gültig"
                : $"⏰ Dieser RefTest ist {totalDays} {(totalDays == 1 ? "Tag" : "Tage")} lang gültig",
            _ => $"⏰ Valid for {totalDays} days"
        };
    }

    private static Dictionary<string, string> InitializeLanguageDisplayNames()
    {
        return new Dictionary<string, string>
        {
            ["en"] = "English",
            ["nl"] = "Nederlands",
            ["fr"] = "Français",
            ["de"] = "Deutsch"
        };
    }

    // Keep every result surface consistent, including reports regenerated in another language.
    private static Dictionary<string, Dictionary<string, string>> WithScoringLabels(
        Dictionary<string, Dictionary<string, string>> translations)
    {
        foreach (var (language, labels) in translations)
        {
            (labels["scoringOutcome"], labels["scoringThreshold"], labels["scoringPassed"],
                labels["scoringFailed"], labels["scoringUngraded"], labels["scoringUnknown"]) = language switch
            {
                "nl" => ("Resultaat", "Slaaggrens", "Geslaagd", "Niet geslaagd", "Niet beoordeeld",
                    "Resultaat niet beschikbaar omdat de oorspronkelijke beoordelingsregels onbekend zijn."),
                "fr" => ("Résultat", "Seuil de réussite", "Réussi", "Échoué", "Non évalué",
                    "Résultat indisponible car les règles de notation d’origine sont inconnues."),
                "de" => ("Ergebnis", "Bestehensgrenze", "Bestanden", "Nicht bestanden", "Nicht bewertet",
                    "Ergebnis nicht verfügbar, da die ursprünglichen Bewertungsregeln unbekannt sind."),
                _ => ("Outcome", "Pass mark", "Passed", "Failed", "Ungraded",
                    "Verdict unavailable because the original scoring rules are unknown.")
            };
            (labels["scoringCorrect"], labels["scoringWrong"], labels["scoringMissed"],
                labels["scoringNegative"], labels["scoringSelectAll"], labels["scoringYes"], labels["scoringNo"]) = language switch
            {
                "nl" => ("Juist antwoord gekozen", "Fout antwoord gekozen", "Juist antwoord gemist",
                    "Negatieve punten per vraag toegestaan", "Nul punten bij selectie van alle antwoorden", "Ja", "Nee"),
                "fr" => ("Bonne réponse cochée", "Mauvaise réponse cochée", "Bonne réponse omise",
                    "Points négatifs autorisés par question", "Zéro point si toutes les réponses sont cochées", "Oui", "Non"),
                "de" => ("Richtige Antwort gewählt", "Falsche Antwort gewählt", "Richtige Antwort ausgelassen",
                    "Minuspunkte pro Frage erlaubt", "Null Punkte bei Auswahl aller Antworten", "Ja", "Nein"),
                _ => ("Correct selection", "Wrong selection", "Missed correct answer",
                    "Negative points allowed per question", "Zero points when all answers are selected", "Yes", "No")
            };
        }

        return translations;
    }

    private static Dictionary<string, Dictionary<string, string>> WithWindowLabels(
        Dictionary<string, Dictionary<string, string>> translations)
    {
        foreach (var (language, labels) in translations)
        {
            (labels["startWindow"], labels["opensAt"], labels["startBefore"]) = language switch
            {
                "nl" => ("Startperiode", "Opent op", "Start vóór"),
                "fr" => ("Plage de début", "Ouverture", "Commencez avant"),
                "de" => ("Startzeitraum", "Geöffnet ab", "Start vor"),
                _ => ("Start window", "Opens", "Start before")
            };
        }

        return translations;
    }

    private static Dictionary<string, Dictionary<string, string>> InitializeEmailInvitationTranslations()
    {
        return new Dictionary<string, Dictionary<string, string>>
        {
            ["en"] = new()
            {
                ["displayName"] = "English",
                ["refTestDetails"] = "RefTest Details",
                ["questions"] = "Questions",
                ["timeLimit"] = "Time Limit",
                ["minutes"] = "minutes",
                ["greeting"] = "Hello",
                ["inviteText"] = "You’re invited to take the RefTest. Check the current start times on the welcome screen.",
                ["finishRule"] = "Once you start, you can use your full time, including approved extensions, even after the start deadline.",
                ["startButton"] = "Open RefTest"
            },
            ["nl"] = new()
            {
                ["displayName"] = "Nederlands",
                ["refTestDetails"] = "RefTest Details",
                ["questions"] = "Vragen",
                ["timeLimit"] = "Tijdslimiet",
                ["minutes"] = "minuten",
                ["greeting"] = "Hallo",
                ["inviteText"] = "Je bent uitgenodigd voor de RefTest. Controleer de actuele starttijden op het welkomstscherm.",
                ["finishRule"] = "Zodra je bent begonnen, krijg je de volledige tijd, inclusief goedgekeurde verlengingen, ook als de starttermijn verstrijkt.",
                ["startButton"] = "RefTest openen"
            },
            ["fr"] = new()
            {
                ["displayName"] = "Français",
                ["refTestDetails"] = "Détails du RefTest",
                ["questions"] = "Questions",
                ["timeLimit"] = "Limite de Temps",
                ["minutes"] = "minutes",
                ["greeting"] = "Bonjour",
                ["inviteText"] = "Vous êtes invité à passer le RefTest. Vérifiez les horaires sur l’écran d’accueil.",
                ["finishRule"] = "Une fois le test commencé, vous disposez de toute la durée prévue, y compris les prolongations accordées, même après l’heure limite de début.",
                ["startButton"] = "Ouvrir le RefTest"
            },
            ["de"] = new()
            {
                ["displayName"] = "Deutsch",
                ["refTestDetails"] = "RefTest-Details",
                ["questions"] = "Fragen",
                ["timeLimit"] = "Zeitlimit",
                ["minutes"] = "Minuten",
                ["greeting"] = "Hallo",
                ["inviteText"] = "Sie sind zum RefTest eingeladen. Prüfen Sie die aktuellen Startzeiten auf der Begrüßungsseite.",
                ["finishRule"] = "Nach dem Start steht Ihnen die volle Prüfungszeit einschließlich genehmigter Verlängerungen zu, auch wenn die Startfrist abläuft.",
                ["startButton"] = "RefTest öffnen"
            }
        };
    }

    private static Dictionary<string, Dictionary<string, string>> InitializeEmailResultsTranslations()
    {
        return new Dictionary<string, Dictionary<string, string>>
        {
            ["en"] = new()
            {
                ["displayName"] = "English",
                ["passed"] = "PASSED",
                ["notPassed"] = "NOT PASSED",
                ["score"] = "Your Score",
                ["scoreOnlyText"] = "Thank you for taking the RefTest. This email contains your score only.",
                ["questions"] = "Q",
                ["answers"] = "A",
                ["percentage"] = "Percentage",
                ["passedMessage"] = "🎉 Congratulations! You passed the RefTest!",
                ["failedMessage"] = "📚 Keep studying and good luck next time!",
                ["greeting"] = "Dear",
                ["passedText"] = "Congratulations! You have successfully passed the RefTest! Your knowledge of handball regulations is excellent.",
                ["failedText"] = "Thank you for taking the RefTest. Please review the rules and try again.",
                ["pdfNote"] = "📎 <strong>Detailed results are available in the attached PDF documents</strong>"
            },
            ["nl"] = new()
            {
                ["displayName"] = "Nederlands",
                ["passed"] = "GESLAAGD",
                ["notPassed"] = "NIET GESLAAGD",
                ["score"] = "Jouw Score",
                ["scoreOnlyText"] = "Bedankt voor je deelname aan de RefTest. Deze e-mail bevat alleen je score.",
                ["questions"] = "V",
                ["answers"] = "A",
                ["percentage"] = "Percentage",
                ["passedMessage"] = "🎉 Gefeliciteerd! Je bent geslaagd!",
                ["failedMessage"] = "📚 Blijf studeren en veel succes volgende keer!",
                ["greeting"] = "Beste",
                ["passedText"] = "Gefeliciteerd! Je bent geslaagd voor de RefTest! Je kennis van handbalregels is uitstekend.",
                ["failedText"] = "Bedankt voor het deelnemen aan de RefTest. Bekijk de regels en probeer het opnieuw.",
                ["pdfNote"] = "📎 <strong>Gedetailleerde resultaten zijn beschikbaar in de bijgevoegde PDF-documenten</strong>"
            },
            ["fr"] = new()
            {
                ["displayName"] = "Français",
                ["passed"] = "RÉUSSI",
                ["notPassed"] = "NON RÉUSSI",
                ["score"] = "Votre Score",
                ["scoreOnlyText"] = "Merci d’avoir passé le RefTest. Ce courriel contient uniquement votre score.",
                ["questions"] = "Q",
                ["answers"] = "R",
                ["percentage"] = "Pourcentage",
                ["passedMessage"] = "🎉 Félicitations ! Vous avez réussi !",
                ["failedMessage"] = "📚 Continuez à étudier et bonne chance la prochaine fois !",
                ["greeting"] = "Bonjour",
                ["passedText"] = "Félicitations! Vous avez réussi le RefTest ! Votre connaissance des règles de handball est excellente.",
                ["failedText"] = "Merci d'avoir participé au RefTest. Veuillez réviser les règles et réessayer.",
                ["pdfNote"] = "📎 <strong>Les résultats détaillés sont disponibles dans les documents PDF joints</strong>"
            },
            ["de"] = new()
            {
                ["displayName"] = "Deutsch",
                ["passed"] = "BESTANDEN",
                ["notPassed"] = "NICHT BESTANDEN",
                ["score"] = "Ihre Punktzahl",
                ["scoreOnlyText"] = "Vielen Dank für Ihre Teilnahme am RefTest. Diese E-Mail enthält nur Ihr Ergebnis.",
                ["questions"] = "F",
                ["answers"] = "A",
                ["percentage"] = "Prozentsatz",
                ["passedMessage"] = "🎉 Herzlichen Glückwunsch! Sie haben bestanden!",
                ["failedMessage"] = "📚 Lernen Sie weiter und viel Glück beim nächsten Mal!",
                ["greeting"] = "Hallo",
                ["passedText"] = "Herzlichen Glückwunsch! Sie haben das RefTest bestanden! Ihre Kenntnisse der Handballregeln sind ausgezeichnet.",
                ["failedText"] = "Vielen Dank, dass Sie am RefTest teilgenommen haben. Bitte überprüfen Sie die Regeln und versuchen Sie es erneut.",
                ["pdfNote"] = "📎 <strong>Detaillierte Ergebnisse sind in den beigefügten PDF-Dokumenten verfügbar</strong>"
            }
        };
    }

    private static Dictionary<string, Dictionary<string, string>> InitializeEmailReportTranslations()
    {
        return new Dictionary<string, Dictionary<string, string>>
        {
            ["en"] = new()
            {
                ["displayName"] = "English",
                ["introText"] = "This is an automatically generated report containing RefTest data.",
                ["subject"] = "RefTest Report",
                ["reportDate"] = "Report Date",
                ["numberOfRefTests"] = "Number of RefTests",
                ["attachmentText"] = "The report is attached in both Excel (.xlsx) and PDF formats.",
                ["excelAttachmentText"] = "The report is attached as an Excel workbook (.xlsx).",
                ["pdfAttachmentText"] = "The report is attached as a PDF.",
                ["reportDetails"] = "Report Details"
            },
            ["nl"] = new()
            {
                ["displayName"] = "Nederlands",
                ["introText"] = "Dit is een automatisch gegenereerd rapport met RefTest-gegevens.",
                ["subject"] = "RefTest Rapport",
                ["reportDate"] = "Rapportdatum",
                ["numberOfRefTests"] = "Aantal RefTests",
                ["attachmentText"] = "U vindt het rapport als Excel-bestand (.xlsx) en als pdf in de bijlage.",
                ["excelAttachmentText"] = "U vindt het rapport als Excel-bestand (.xlsx) in de bijlage.",
                ["pdfAttachmentText"] = "U vindt het rapport als pdf in de bijlage.",
                ["reportDetails"] = "Rapportdetails"
            },
            ["fr"] = new()
            {
                ["displayName"] = "Français",
                ["introText"] = "Ceci est un rapport généré automatiquement contenant des données RefTest.",
                ["subject"] = "Rapport RefTest",
                ["reportDate"] = "Date du Rapport",
                ["numberOfRefTests"] = "Nombre de RefTests",
                ["attachmentText"] = "Le rapport est joint aux formats Excel (.xlsx) et PDF.",
                ["excelAttachmentText"] = "Le rapport est joint au format Excel (.xlsx).",
                ["pdfAttachmentText"] = "Le rapport est joint au format PDF.",
                ["reportDetails"] = "Détails du Rapport"
            },
            ["de"] = new()
            {
                ["displayName"] = "Deutsch",
                ["introText"] = "Dies ist ein automatisch generierter Bericht mit RefTest-Daten.",
                ["subject"] = "RefTest Bericht",
                ["reportDate"] = "Berichtsdatum",
                ["numberOfRefTests"] = "Anzahl der RefTests",
                ["attachmentText"] = "Im Anhang finden Sie den Bericht als Excel-Datei (.xlsx) und als PDF.",
                ["excelAttachmentText"] = "Im Anhang finden Sie den Bericht als Excel-Datei (.xlsx).",
                ["pdfAttachmentText"] = "Im Anhang finden Sie den Bericht als PDF.",
                ["reportDetails"] = "Berichtsdetails"
            }
        };
    }

    private static Dictionary<string, Dictionary<string, string>> InitializeEmailApprovalNotificationTranslations()
    {
        return new Dictionary<string, Dictionary<string, string>>
        {
            ["en"] = new()
            {
                ["subject"] = "RefTests Awaiting Your Approval",
                ["heading"] = "RefTests Awaiting Approval",
                ["introText"] = "The following RefTests were created and require your approval before invitations are sent.",
                ["createdBy"] = "Created by",
                ["title"] = "Title",
                ["tableNameHeader"] = "Name",
                ["tableEmailHeader"] = "Email",
                ["reviewButton"] = "Review Pending Tests",
                ["footerNote"] = "You are receiving this email because you have approval rights in RefTest Management."
            },
            ["nl"] = new()
            {
                ["subject"] = "RefTests wachten op uw goedkeuring",
                ["heading"] = "RefTests wachten op goedkeuring",
                ["introText"] = "De volgende RefTests zijn aangemaakt en wachten op uw goedkeuring voordat uitnodigingen worden verstuurd.",
                ["createdBy"] = "Aangemaakt door",
                ["title"] = "Titel",
                ["tableNameHeader"] = "Naam",
                ["tableEmailHeader"] = "E-mail",
                ["reviewButton"] = "Openstaande tests beoordelen",
                ["footerNote"] = "U ontvangt deze e-mail omdat u goedkeuringsrechten heeft in RefTest Management."
            },
            ["fr"] = new()
            {
                ["subject"] = "RefTests en attente de votre approbation",
                ["heading"] = "RefTests en attente d'approbation",
                ["introText"] = "Les RefTests suivants ont été créés et nécessitent votre approbation avant l'envoi des invitations.",
                ["createdBy"] = "Créé par",
                ["title"] = "Titre",
                ["tableNameHeader"] = "Nom",
                ["tableEmailHeader"] = "E-mail",
                ["reviewButton"] = "Examiner les tests en attente",
                ["footerNote"] = "Vous recevez cet e-mail car vous disposez de droits d'approbation dans RefTest Management."
            },
            ["de"] = new()
            {
                ["subject"] = "RefTests warten auf Ihre Genehmigung",
                ["heading"] = "RefTests warten auf Genehmigung",
                ["introText"] = "Die folgenden RefTests wurden erstellt und warten auf Ihre Genehmigung, bevor Einladungen verschickt werden.",
                ["createdBy"] = "Erstellt von",
                ["title"] = "Titel",
                ["tableNameHeader"] = "Name",
                ["tableEmailHeader"] = "E-Mail",
                ["reviewButton"] = "Ausstehende Tests prüfen",
                ["footerNote"] = "Sie erhalten diese E-Mail, weil Sie Genehmigungsrechte in RefTest Management haben."
            }
        };
    }

    private static Dictionary<string, Dictionary<string, string>> InitializeEmailApprovalApprovedTranslations()
    {
        return new Dictionary<string, Dictionary<string, string>>
        {
            ["en"] = new()
            {
                ["subject"] = "Your RefTests Have Been Approved",
                ["heading"] = "RefTests Approved ✅",
                ["introText"] = "The following RefTests you created have been approved.",
                ["approvedBy"] = "Approved by",
                ["title"] = "Title",
                ["tableNameHeader"] = "Name",
                ["tableEmailHeader"] = "Email",
                ["footerNote"] = "You are receiving this email because you created these RefTests."
            },
            ["nl"] = new()
            {
                ["subject"] = "Uw RefTests zijn goedgekeurd",
                ["heading"] = "RefTests goedgekeurd ✅",
                ["introText"] = "De volgende RefTests die u hebt aangemaakt, zijn goedgekeurd.",
                ["approvedBy"] = "Goedgekeurd door",
                ["title"] = "Titel",
                ["tableNameHeader"] = "Naam",
                ["tableEmailHeader"] = "E-mail",
                ["footerNote"] = "U ontvangt deze e-mail omdat u deze RefTests heeft aangemaakt."
            },
            ["fr"] = new()
            {
                ["subject"] = "Vos RefTests ont été approuvés",
                ["heading"] = "RefTests approuvés ✅",
                ["introText"] = "Les RefTests suivants que vous avez créés ont été approuvés.",
                ["approvedBy"] = "Approuvé par",
                ["title"] = "Titre",
                ["tableNameHeader"] = "Nom",
                ["tableEmailHeader"] = "E-mail",
                ["footerNote"] = "Vous recevez cet e-mail car vous avez créé ces RefTests."
            },
            ["de"] = new()
            {
                ["subject"] = "Ihre RefTests wurden genehmigt",
                ["heading"] = "RefTests genehmigt ✅",
                ["introText"] = "Die folgenden von Ihnen erstellten RefTests wurden genehmigt.",
                ["approvedBy"] = "Genehmigt von",
                ["title"] = "Titel",
                ["tableNameHeader"] = "Name",
                ["tableEmailHeader"] = "E-Mail",
                ["footerNote"] = "Sie erhalten diese E-Mail, weil Sie diese RefTests erstellt haben."
            }
        };
    }

    private static Dictionary<string, Dictionary<string, string>> InitializeEmailApprovalRejectedTranslations()
    {
        return new Dictionary<string, Dictionary<string, string>>
        {
            ["en"] = new()
            {
                ["subject"] = "Your RefTests Have Been Rejected",
                ["heading"] = "RefTests Rejected ❌",
                ["introText"] = "Unfortunately, the following RefTests you created have been rejected.",
                ["rejectedBy"] = "Rejected by",
                ["title"] = "Title",
                ["reason"] = "Reason",
                ["tableNameHeader"] = "Name",
                ["tableEmailHeader"] = "Email",
                ["footerNote"] = "You are receiving this email because you created these RefTests."
            },
            ["nl"] = new()
            {
                ["subject"] = "Uw RefTests zijn afgewezen",
                ["heading"] = "RefTests afgewezen ❌",
                ["introText"] = "Helaas zijn de volgende RefTests die u heeft aangemaakt afgewezen.",
                ["rejectedBy"] = "Afgewezen door",
                ["title"] = "Titel",
                ["reason"] = "Reden",
                ["tableNameHeader"] = "Naam",
                ["tableEmailHeader"] = "E-mail",
                ["footerNote"] = "U ontvangt deze e-mail omdat u deze RefTests heeft aangemaakt."
            },
            ["fr"] = new()
            {
                ["subject"] = "Vos RefTests ont été refusés",
                ["heading"] = "RefTests refusés ❌",
                ["introText"] = "Malheureusement, les RefTests suivants que vous avez créés ont été refusés.",
                ["rejectedBy"] = "Refusé par",
                ["title"] = "Titre",
                ["reason"] = "Raison",
                ["tableNameHeader"] = "Nom",
                ["tableEmailHeader"] = "E-mail",
                ["footerNote"] = "Vous recevez cet e-mail car vous avez créé ces RefTests."
            },
            ["de"] = new()
            {
                ["subject"] = "Ihre RefTests wurden abgelehnt",
                ["heading"] = "RefTests abgelehnt ❌",
                ["introText"] = "Leider wurden die folgenden RefTests, die Sie erstellt haben, abgelehnt.",
                ["rejectedBy"] = "Abgelehnt von",
                ["title"] = "Titel",
                ["reason"] = "Grund",
                ["tableNameHeader"] = "Name",
                ["tableEmailHeader"] = "E-Mail",
                ["footerNote"] = "Sie erhalten diese E-Mail, weil Sie diese RefTests erstellt haben."
            }
        };
    }

    private static Dictionary<string, Dictionary<string, string>> InitializeEmailPersonalDataExportVerificationTranslations()
    {
        return new Dictionary<string, Dictionary<string, string>>
        {
            ["en"] = new()
            {
                ["subject"] = "Confirm your personal data export request",
                ["heading"] = "Confirm your email address",
                ["introText"] = "Confirm only if you requested a copy of your saved data, including any exam records and participant group memberships. If you share this mailbox, contact the privacy team listed in the privacy notice instead of confirming.",
                ["confirmButton"] = "Confirm request",
                ["expiryNote"] = "This confirmation link expires in {0} hours.",
                ["ignoreNote"] = "If you did not request this, you can ignore this email. No export will be prepared."
            },
            ["nl"] = new()
            {
                ["subject"] = "Bevestig uw aanvraag voor een kopie van uw persoonsgegevens",
                ["heading"] = "Bevestig uw e-mailadres",
                ["introText"] = "Bevestig alleen als u een kopie van uw opgeslagen gegevens hebt aangevraagd, inclusief eventuele examengegevens en lidmaatschappen van deelnemersgroepen. Deelt u deze mailbox? Bevestig dan niet en neem via de privacyverklaring contact op met het privacyteam.",
                ["confirmButton"] = "Aanvraag bevestigen",
                ["expiryNote"] = "Deze bevestigingslink verloopt over {0} uur.",
                ["ignoreNote"] = "Hebt u dit niet aangevraagd? U kunt deze e-mail negeren. Er wordt geen export voorbereid."
            },
            ["fr"] = new()
            {
                ["subject"] = "Confirmez votre demande d’exportation de données personnelles",
                ["heading"] = "Confirmez votre adresse e-mail",
                ["introText"] = "Confirmez uniquement si vous avez demandé une copie de vos données enregistrées, y compris vos éventuels examens et inscriptions à des groupes de participants. Si vous partagez cette boîte mail, ne confirmez pas. Contactez l’équipe chargée de la protection des données indiquée dans la déclaration de confidentialité.",
                ["confirmButton"] = "Confirmer la demande",
                ["expiryNote"] = "Ce lien de confirmation expire dans {0} heures.",
                ["ignoreNote"] = "Si vous n’avez pas fait cette demande, vous pouvez ignorer cet e-mail. Aucune exportation ne sera préparée."
            },
            ["de"] = new()
            {
                ["subject"] = "Bestätigen Sie Ihre Anfrage zum Export personenbezogener Daten",
                ["heading"] = "Bestätigen Sie Ihre E-Mail-Adresse",
                ["introText"] = "Bestätigen Sie nur, wenn Sie eine Kopie Ihrer gespeicherten Daten einschließlich etwaiger Prüfungsdaten und Mitgliedschaften in Teilnehmergruppen angefordert haben. Wenn Sie dieses Postfach mit anderen teilen, bestätigen Sie die Anfrage nicht. Wenden Sie sich an das in der Datenschutzerklärung genannte Datenschutzteam.",
                ["confirmButton"] = "Anfrage bestätigen",
                ["expiryNote"] = "Dieser Bestätigungslink läuft in {0} Stunden ab.",
                ["ignoreNote"] = "Wenn Sie diese Anfrage nicht gestellt haben, können Sie diese E-Mail ignorieren. Es wird kein Export vorbereitet."
            }
        };
    }

    private static Dictionary<string, Dictionary<string, string>> InitializeEmailPersonalDataExportDeliveryTranslations()
    {
        return new Dictionary<string, Dictionary<string, string>>
        {
            ["en"] = new()
            {
                ["subject"] = "Your personal data export",
                ["heading"] = "Your RefTest personal data",
                ["body"] = "Attached is the PDF copy of your saved data. It may include exam records and participant group memberships. For help with a shared mailbox, contact the privacy team listed in the privacy notice."
            },
            ["nl"] = new()
            {
                ["subject"] = "Uw export van persoonsgegevens",
                ["heading"] = "Uw RefTest-persoonsgegevens",
                ["body"] = "In de bijlage vindt u de PDF met uw opgeslagen gegevens. Deze kan examengegevens en lidmaatschappen van deelnemersgroepen bevatten. Deelt u deze mailbox? Neem voor hulp via de privacyverklaring contact op met het privacyteam."
            },
            ["fr"] = new()
            {
                ["subject"] = "Votre exportation de données personnelles",
                ["heading"] = "Vos données personnelles RefTest",
                ["body"] = "Vous trouverez en pièce jointe le PDF de vos données enregistrées. Il peut inclure vos examens et inscriptions à des groupes de participants. Si vous partagez cette boîte mail, contactez l’équipe chargée de la protection des données indiquée dans la déclaration de confidentialité."
            },
            ["de"] = new()
            {
                ["subject"] = "Ihr Export personenbezogener Daten",
                ["heading"] = "Ihre RefTest-Daten",
                ["body"] = "Im Anhang finden Sie die PDF-Datei mit Ihren gespeicherten Daten. Sie kann Prüfungsdaten und Mitgliedschaften in Teilnehmergruppen enthalten. Wenn Sie dieses Postfach mit anderen teilen, hilft Ihnen das in der Datenschutzerklärung genannte Datenschutzteam."
            }
        };
    }

    private static Dictionary<string, Dictionary<string, string>> InitializeEmailPrivacyWithdrawalVerificationTranslations()
    {
        return new Dictionary<string, Dictionary<string, string>>
        {
            ["en"] = new()
            {
                ["subject"] = "Confirm your consent withdrawal request",
                ["heading"] = "Confirm your email address",
                ["introText"] = "Confirm only if you asked to withdraw consent for your RefTests and remove your entries from reusable participant groups. If this mailbox is shared, contact the privacy team instead of confirming.",
                ["confirmButton"] = "Confirm withdrawal",
                ["expiryNote"] = "This withdrawal confirmation link expires in {0} hours.",
                ["ignoreNote"] = "If you did not request this, you can ignore this email. No RefTest data will be anonymized."
            },
            ["nl"] = new()
            {
                ["subject"] = "Bevestig uw aanvraag om uw toestemming in te trekken",
                ["heading"] = "Bevestig uw e-mailadres",
                ["introText"] = "Bevestig alleen als u uw toestemming voor uw RefTests wilt intrekken en uw gegevens uit herbruikbare deelnemersgroepen wilt verwijderen. Deelt u deze mailbox? Neem dan contact op met het privacyteam in plaats van te bevestigen.",
                ["confirmButton"] = "Intrekking bevestigen",
                ["expiryNote"] = "Deze bevestigingslink voor de intrekking verloopt over {0} uur.",
                ["ignoreNote"] = "Hebt u dit niet aangevraagd? U kunt deze e-mail negeren. Er worden geen RefTest-gegevens geanonimiseerd."
            },
            ["fr"] = new()
            {
                ["subject"] = "Confirmez votre demande de retrait du consentement",
                ["heading"] = "Confirmez votre adresse e-mail",
                ["introText"] = "Confirmez uniquement si vous avez demandé le retrait de votre consentement pour vos RefTests et la suppression de vos inscriptions dans les groupes de participants réutilisables. Si vous partagez cette adresse, contactez plutôt le service chargé de la protection des données.",
                ["confirmButton"] = "Confirmer le retrait",
                ["expiryNote"] = "Ce lien de confirmation du retrait expire dans {0} heures.",
                ["ignoreNote"] = "Si vous n’avez pas fait cette demande, vous pouvez ignorer cet e-mail. Aucune donnée RefTest ne sera anonymisée."
            },
            ["de"] = new()
            {
                ["subject"] = "Bestätigen Sie Ihren Antrag auf Widerruf der Einwilligung",
                ["heading"] = "Bestätigen Sie Ihre E-Mail-Adresse",
                ["introText"] = "Bestätigen Sie nur, wenn Sie Ihre Einwilligung für Ihre RefTests widerrufen und Ihre Einträge aus wiederverwendbaren Teilnehmergruppen entfernen möchten. Wenn Sie dieses Postfach mit anderen teilen, wenden Sie sich stattdessen an die Datenschutzstelle.",
                ["confirmButton"] = "Widerruf bestätigen",
                ["expiryNote"] = "Dieser Bestätigungslink für den Widerruf läuft in {0} Stunden ab.",
                ["ignoreNote"] = "Wenn Sie diese Anfrage nicht gestellt haben, können Sie diese E-Mail ignorieren. Es werden keine RefTest-Daten anonymisiert."
            }
        };
    }

    private static Dictionary<string, Dictionary<string, string>> InitializePdfResultsTranslations()    {
        return new Dictionary<string, Dictionary<string, string>>
        {
            ["en"] = new()
            {
                ["resultsTitle"] = "Your Results",
                ["name"] = "Name",
                ["percentage"] = "Percentage",
                ["score"] = "Your score",
                ["questions"] = "Q",
                ["answers"] = "A",
                ["reviewAnswers"] = "Review Answers",
                ["question"] = "Question",
                ["yourAnswer"] = "Your answer",
                ["correctAnswer"] = "Correct answer"
            },
            ["nl"] = new()
            {
                ["resultsTitle"] = "Jouw Resultaten",
                ["name"] = "Naam",
                ["percentage"] = "Percentage",
                ["score"] = "Jouw score",
                ["questions"] = "V",
                ["answers"] = "A",
                ["reviewAnswers"] = "Antwoorden Beoordelen",
                ["question"] = "Vraag",
                ["yourAnswer"] = "Jouw antwoord",
                ["correctAnswer"] = "Juist antwoord"
            },
            ["fr"] = new()
            {
                ["resultsTitle"] = "Vos Résultats",
                ["name"] = "Nom",
                ["percentage"] = "Pourcentage",
                ["score"] = "Votre score",
                ["questions"] = "Q",
                ["answers"] = "R",
                ["reviewAnswers"] = "Réviser les Réponses",
                ["question"] = "Question",
                ["yourAnswer"] = "Votre réponse",
                ["correctAnswer"] = "Réponse correcte"
            },
            ["de"] = new()
            {
                ["resultsTitle"] = "Ihre Ergebnisse",
                ["name"] = "Name",
                ["percentage"] = "Prozent",
                ["score"] = "Ihre Punktzahl",
                ["questions"] = "F",
                ["answers"] = "A",
                ["reviewAnswers"] = "Antworten Überprüfen",
                ["question"] = "Frage",
                ["yourAnswer"] = "Ihre Antwort",
                ["correctAnswer"] = "Richtige Antwort"
            }
        };
    }

    private static Dictionary<string, Dictionary<string, string>> InitializePdfPersonalDataExportTranslations()
    {
        return new Dictionary<string, Dictionary<string, string>>
        {
            ["en"] = new()
            {
                ["title"] = "Personal data export",
                ["resultWithheld"] = "Your score and related audit details are withheld until publication. This request has been flagged for privacy follow-up.",
                ["reviewWithheld"] = "Your answer review and related audit details are withheld until publication. This request has been flagged for privacy follow-up.",
                ["historyWithheld"] = "Some earlier results could not be verified. Related audit details are withheld and this request has been flagged for privacy follow-up.",
                ["recipientEmail"] = "Verified email address",
                ["refTest"] = "RefTest record",
                ["participantGroup"] = "Participant group {0}",
                ["membershipConfirmed"] = "Last confirmed by staff",
                ["membershipExpiry"] = "Expiry date",
                ["membershipStatus"] = "Membership status",
                ["membershipActive"] = "Active",
                ["membershipExpired"] = "Expired and awaiting deletion",
                ["firstName"] = "First name",
                ["lastName"] = "Last name",
                ["email"] = "Email",
                ["numberOfQuestions"] = "Number of questions",
                ["maxTimeInMinutes"] = "Time limit (minutes)",
                ["createdAt"] = "Created on",
                ["startedAt"] = "Started on",
                ["completedAt"] = "Completed on",
                ["expiredAt"] = "Expired on",
                ["questionScore"] = "Question score",
                ["answerScore"] = "Answer score",
                ["answerTotal"] = "Total answers",
                ["percentage"] = "Percentage",
                ["language"] = "Language",
                ["privacyNoticeVersion"] = "Privacy notice version",
                ["privacyNoticeAcceptedAt"] = "Privacy notice accepted on",
                ["scheduledAt"] = "Scheduled for",
                ["events"] = "Retained audit history",
                ["eventType"] = "Event type",
                ["event.RefTestCreated"] = "Created",
                ["event.RefTestDetailsUpdated"] = "Participant details updated",
                ["event.RefTestConfigurationUpdated"] = "Configuration updated",
                ["event.RefTestNotificationSettingsUpdated"] = "Notification settings updated",
                ["event.RefTestTimeExtended"] = "Time extended",
                ["event.RefTestSoftReset"] = "RefTest reset",
                ["event.RefTestStarted"] = "Started",
                ["event.RefTestPrivacyNoticeAccepted"] = "Privacy notice accepted",
                ["event.RefTestPrivacyNoticeAcknowledged"] = "Later privacy notice acknowledged",
                ["noticeLanguage"] = "Privacy notice language",
                ["noticeStartedAt"] = "Exam started under this notice",
                ["noticeHistoryWithheld"] = "Some notice records require separate identity verification.",
                ["event.RefTestCompleted"] = "Completed",
                ["event.RefTestApproved"] = "Approved",
                ["event.RefTestRejected"] = "Rejected",
                ["event.RefTestExpired"] = "Expired",
                ["event.RefTestDeleted"] = "Deleted",
                ["event.RefTestAnonymized"] = "Personal data anonymized",
                ["event.RefTestRevived"] = "Revived",
                ["event.RefTestInvitationSent"] = "Invitation sent",
                ["event.RefTestResultsSent"] = "Results sent",
                ["event.RefTestTokenRegenerated"] = "Invitation token regenerated",
                ["event.RefTestHardReset"] = "RefTest fully reset",
                ["timestamp"] = "Recorded at",
                ["actor"] = "Action by",
                ["actorEmail"] = "Actor email",
                ["actorParticipant"] = "Participant",
                ["actorVerifiedParticipant"] = "Verified participant",
                ["actorSystem"] = "System",
                ["actorStaff"] = "Staff member",
                ["actorOther"] = "Other",
                ["details"] = "Event details",
                ["archived"] = "Archived",
                ["redactedAt"] = "Details redacted on",
                ["yes"] = "Yes",
                ["no"] = "No",
                ["notRecorded"] = "Not recorded",
                ["noDetails"] = "No event details retained",
                ["detail.title"] = "RefTest title",
                ["detail.firstName"] = "First name",
                ["detail.lastName"] = "Last name",
                ["detail.email"] = "Email address",
                ["detail.numberOfQuestions"] = "Number of questions",
                ["detail.maxTimeInMinutes"] = "Time limit (minutes)",
                ["detail.sendInvitationsAutomatically"] = "Send invitations automatically",
                ["detail.sendResultsAutomatically"] = "Send results automatically",
                ["detail.requiresApproval"] = "Approval required",
                ["detail.questionPoolCount"] = "Question pool size",
                ["detail.additionalMinutes"] = "Additional time (minutes)",
                ["detail.tokenRegenerated"] = "Invitation token regenerated",
                ["detail.noticeVersion"] = "Privacy notice version",
                ["detail.questionScore"] = "Question score",
                ["detail.answerScore"] = "Answer score",
                ["detail.answerTotal"] = "Total answers",
                ["detail.percentage"] = "Score percentage",
                ["detail.startReason"] = "Start reason",
                ["detail.reason"] = "Reason",
                ["detail.old"] = "Previous value",
                ["detail.new"] = "New value",
                ["detail.oldValue"] = "Previous value",
                ["detail.newValue"] = "New value",
                ["part"] = "Part {0} of {1}",
                ["continued"] = "continued",
                ["version"] = "Version",
                ["page"] = "Page",
                ["of"] = "of",
                ["footer"] = "RefTest Management — Personal data export"
            },
            ["nl"] = new()
            {
                ["title"] = "Export van persoonsgegevens",
                ["resultWithheld"] = "Uw score en de bijbehorende logboekgegevens blijven verborgen tot de publicatie. Uw verzoek is gemarkeerd voor opvolging door het privacyteam.",
                ["reviewWithheld"] = "De beoordeling van uw antwoorden en de bijbehorende logboekgegevens blijven verborgen tot de publicatie. Uw verzoek is gemarkeerd voor opvolging door het privacyteam.",
                ["historyWithheld"] = "Sommige eerdere resultaten konden niet worden geverifieerd. De bijbehorende logboekgegevens zijn verborgen en uw verzoek is gemarkeerd voor opvolging door het privacyteam.",
                ["recipientEmail"] = "Geverifieerd e-mailadres",
                ["refTest"] = "RefTest-record",
                ["participantGroup"] = "Deelnemersgroep {0}",
                ["membershipConfirmed"] = "Laatst bevestigd door een medewerker",
                ["membershipExpiry"] = "Vervaldatum",
                ["membershipStatus"] = "Status van het lidmaatschap",
                ["membershipActive"] = "Actief",
                ["membershipExpired"] = "Verlopen en in afwachting van verwijdering",
                ["firstName"] = "Voornaam",
                ["lastName"] = "Achternaam",
                ["email"] = "E-mailadres",
                ["numberOfQuestions"] = "Aantal vragen",
                ["maxTimeInMinutes"] = "Tijdslimiet (minuten)",
                ["createdAt"] = "Aangemaakt op",
                ["startedAt"] = "Gestart op",
                ["completedAt"] = "Voltooid op",
                ["expiredAt"] = "Verlopen op",
                ["questionScore"] = "Vragenscore",
                ["answerScore"] = "Antwoordscore",
                ["answerTotal"] = "Totaal aantal antwoorden",
                ["percentage"] = "Percentage",
                ["language"] = "Taal",
                ["privacyNoticeVersion"] = "Versie privacyverklaring",
                ["privacyNoticeAcceptedAt"] = "Privacyverklaring aanvaard op",
                ["scheduledAt"] = "Gepland voor",
                ["events"] = "Bewaarde auditgeschiedenis",
                ["eventType"] = "Gebeurtenistype",
                ["event.RefTestCreated"] = "Aangemaakt",
                ["event.RefTestDetailsUpdated"] = "Deelnemergegevens bijgewerkt",
                ["event.RefTestConfigurationUpdated"] = "Configuratie bijgewerkt",
                ["event.RefTestNotificationSettingsUpdated"] = "Meldingsinstellingen bijgewerkt",
                ["event.RefTestTimeExtended"] = "Tijd verlengd",
                ["event.RefTestSoftReset"] = "RefTest gereset",
                ["event.RefTestStarted"] = "Gestart",
                ["event.RefTestPrivacyNoticeAccepted"] = "Privacyverklaring aanvaard",
                ["event.RefTestPrivacyNoticeAcknowledged"] = "Kennisname van latere privacyverklaring bevestigd",
                ["noticeLanguage"] = "Taal van de privacyverklaring",
                ["noticeStartedAt"] = "Examen gestart met deze verklaring",
                ["noticeHistoryWithheld"] = "Sommige gegevens over de privacyverklaring vereisen een aparte identiteitscontrole.",
                ["event.RefTestCompleted"] = "Voltooid",
                ["event.RefTestApproved"] = "Goedgekeurd",
                ["event.RefTestRejected"] = "Afgewezen",
                ["event.RefTestExpired"] = "Verlopen",
                ["event.RefTestDeleted"] = "Verwijderd",
                ["event.RefTestAnonymized"] = "Persoonsgegevens geanonimiseerd",
                ["event.RefTestRevived"] = "Opnieuw geactiveerd",
                ["event.RefTestInvitationSent"] = "Uitnodiging verzonden",
                ["event.RefTestResultsSent"] = "Resultaten verzonden",
                ["event.RefTestTokenRegenerated"] = "Uitnodigingstoken vernieuwd",
                ["event.RefTestHardReset"] = "RefTest volledig gereset",
                ["timestamp"] = "Vastgelegd op",
                ["actor"] = "Uitgevoerd door",
                ["actorEmail"] = "E-mailadres actor",
                ["actorParticipant"] = "Deelnemer",
                ["actorVerifiedParticipant"] = "Geverifieerde deelnemer",
                ["actorSystem"] = "Systeem",
                ["actorStaff"] = "Medewerker",
                ["actorOther"] = "Overige",
                ["details"] = "Gebeurtenisdetails",
                ["archived"] = "Gearchiveerd",
                ["redactedAt"] = "Details gewist op",
                ["yes"] = "Ja",
                ["no"] = "Nee",
                ["notRecorded"] = "Niet geregistreerd",
                ["noDetails"] = "Geen gebeurtenisdetails bewaard",
                ["detail.title"] = "RefTest-titel",
                ["detail.firstName"] = "Voornaam",
                ["detail.lastName"] = "Achternaam",
                ["detail.email"] = "E-mailadres",
                ["detail.numberOfQuestions"] = "Aantal vragen",
                ["detail.maxTimeInMinutes"] = "Tijdslimiet (minuten)",
                ["detail.sendInvitationsAutomatically"] = "Uitnodigingen automatisch verzenden",
                ["detail.sendResultsAutomatically"] = "Resultaten automatisch verzenden",
                ["detail.requiresApproval"] = "Goedkeuring vereist",
                ["detail.questionPoolCount"] = "Aantal vragen in de vraagpool",
                ["detail.additionalMinutes"] = "Extra tijd (minuten)",
                ["detail.tokenRegenerated"] = "Uitnodigingstoken vernieuwd",
                ["detail.noticeVersion"] = "Versie privacyverklaring",
                ["detail.questionScore"] = "Vragenscore",
                ["detail.answerScore"] = "Antwoordscore",
                ["detail.answerTotal"] = "Totaal aantal antwoorden",
                ["detail.percentage"] = "Scorepercentage",
                ["detail.startReason"] = "Startreden",
                ["detail.reason"] = "Reden",
                ["detail.old"] = "Oude waarde",
                ["detail.new"] = "Nieuwe waarde",
                ["detail.oldValue"] = "Oude waarde",
                ["detail.newValue"] = "Nieuwe waarde",
                ["part"] = "Deel {0} van {1}",
                ["continued"] = "vervolg",
                ["version"] = "Versie",
                ["page"] = "Pagina",
                ["of"] = "van",
                ["footer"] = "RefTest Management — Export van persoonsgegevens"
            },
            ["fr"] = new()
            {
                ["title"] = "Exportation de données personnelles",
                ["resultWithheld"] = "Votre score et les données du journal d’audit associées restent masqués jusqu’à leur publication. Votre demande a été signalée pour suivi par l’équipe chargée de la protection des données.",
                ["reviewWithheld"] = "Le corrigé de vos réponses et les données du journal d’audit associées restent masqués jusqu’à leur publication. Votre demande a été signalée pour suivi par l’équipe chargée de la protection des données.",
                ["historyWithheld"] = "Certains résultats antérieurs n’ont pas pu être vérifiés. Les données du journal d’audit associées sont masquées et votre demande a été signalée pour suivi par l’équipe chargée de la protection des données.",
                ["recipientEmail"] = "Adresse e-mail vérifiée",
                ["refTest"] = "Dossier RefTest",
                ["participantGroup"] = "Groupe de participants {0}",
                ["membershipConfirmed"] = "Dernière confirmation par le personnel",
                ["membershipExpiry"] = "Date d’expiration",
                ["membershipStatus"] = "État de l’inscription",
                ["membershipActive"] = "Active",
                ["membershipExpired"] = "Expirée, en attente de suppression",
                ["firstName"] = "Prénom",
                ["lastName"] = "Nom",
                ["email"] = "Adresse e-mail",
                ["numberOfQuestions"] = "Nombre de questions",
                ["maxTimeInMinutes"] = "Limite de temps (minutes)",
                ["createdAt"] = "Créé le",
                ["startedAt"] = "Commencé le",
                ["completedAt"] = "Terminé le",
                ["expiredAt"] = "Expiré le",
                ["questionScore"] = "Score des questions",
                ["answerScore"] = "Score des réponses",
                ["answerTotal"] = "Nombre total de réponses",
                ["percentage"] = "Pourcentage",
                ["language"] = "Langue",
                ["privacyNoticeVersion"] = "Version de l’avis de confidentialité",
                ["privacyNoticeAcceptedAt"] = "Avis de confidentialité accepté le",
                ["scheduledAt"] = "Prévu le",
                ["events"] = "Historique d’audit conservé",
                ["eventType"] = "Type d’événement",
                ["event.RefTestCreated"] = "Créé",
                ["event.RefTestDetailsUpdated"] = "Données du participant modifiées",
                ["event.RefTestConfigurationUpdated"] = "Configuration modifiée",
                ["event.RefTestNotificationSettingsUpdated"] = "Paramètres de notification modifiés",
                ["event.RefTestTimeExtended"] = "Durée prolongée",
                ["event.RefTestSoftReset"] = "RefTest réinitialisé",
                ["event.RefTestStarted"] = "Commencé",
                ["event.RefTestPrivacyNoticeAccepted"] = "Avis de confidentialité accepté",
                ["event.RefTestPrivacyNoticeAcknowledged"] = "Prise de connaissance d’un avis de confidentialité ultérieur",
                ["noticeLanguage"] = "Langue de l’avis de confidentialité",
                ["noticeStartedAt"] = "Examen commencé sous cet avis",
                ["noticeHistoryWithheld"] = "Certaines données relatives aux avis nécessitent une vérification d’identité distincte.",
                ["event.RefTestCompleted"] = "Terminé",
                ["event.RefTestApproved"] = "Approuvé",
                ["event.RefTestRejected"] = "Refusé",
                ["event.RefTestExpired"] = "Expiré",
                ["event.RefTestDeleted"] = "Supprimé",
                ["event.RefTestAnonymized"] = "Données personnelles anonymisées",
                ["event.RefTestRevived"] = "Réactivé",
                ["event.RefTestInvitationSent"] = "Invitation envoyée",
                ["event.RefTestResultsSent"] = "Résultats envoyés",
                ["event.RefTestTokenRegenerated"] = "Jeton d’invitation renouvelé",
                ["event.RefTestHardReset"] = "RefTest entièrement réinitialisé",
                ["timestamp"] = "Enregistré le",
                ["actor"] = "Effectué par",
                ["actorEmail"] = "E-mail de l’auteur",
                ["actorParticipant"] = "Participant",
                ["actorVerifiedParticipant"] = "Participant vérifié",
                ["actorSystem"] = "Système",
                ["actorStaff"] = "Membre du personnel",
                ["actorOther"] = "Autre",
                ["details"] = "Détails de l’événement",
                ["archived"] = "Archivé",
                ["redactedAt"] = "Détails expurgés le",
                ["yes"] = "Oui",
                ["no"] = "Non",
                ["notRecorded"] = "Non enregistré",
                ["noDetails"] = "Aucun détail d’événement conservé",
                ["detail.title"] = "Titre du RefTest",
                ["detail.firstName"] = "Prénom",
                ["detail.lastName"] = "Nom",
                ["detail.email"] = "Adresse e-mail",
                ["detail.numberOfQuestions"] = "Nombre de questions",
                ["detail.maxTimeInMinutes"] = "Limite de temps (minutes)",
                ["detail.sendInvitationsAutomatically"] = "Envoyer les invitations automatiquement",
                ["detail.sendResultsAutomatically"] = "Envoyer les résultats automatiquement",
                ["detail.requiresApproval"] = "Approbation requise",
                ["detail.questionPoolCount"] = "Nombre de questions dans la réserve",
                ["detail.additionalMinutes"] = "Temps supplémentaire (minutes)",
                ["detail.tokenRegenerated"] = "Jeton d’invitation renouvelé",
                ["detail.noticeVersion"] = "Version de l’avis de confidentialité",
                ["detail.questionScore"] = "Score des questions",
                ["detail.answerScore"] = "Score des réponses",
                ["detail.answerTotal"] = "Nombre total de réponses",
                ["detail.percentage"] = "Pourcentage du score",
                ["detail.startReason"] = "Motif du démarrage",
                ["detail.reason"] = "Motif",
                ["detail.old"] = "Valeur précédente",
                ["detail.new"] = "Nouvelle valeur",
                ["detail.oldValue"] = "Valeur précédente",
                ["detail.newValue"] = "Nouvelle valeur",
                ["part"] = "Partie {0} sur {1}",
                ["continued"] = "suite",
                ["version"] = "Version",
                ["page"] = "Page",
                ["of"] = "sur",
                ["footer"] = "RefTest Management — Exportation de données personnelles"
            },
            ["de"] = new()
            {
                ["title"] = "Export personenbezogener Daten",
                ["resultWithheld"] = "Ihr Ergebnis und die zugehörigen Protokolldaten bleiben bis zur Veröffentlichung ausgeblendet. Ihre Anfrage wurde zur Nachverfolgung durch das Datenschutzteam markiert.",
                ["reviewWithheld"] = "Die Auswertung Ihrer Antworten und die zugehörigen Protokolldaten bleiben bis zur Veröffentlichung ausgeblendet. Ihre Anfrage wurde zur Nachverfolgung durch das Datenschutzteam markiert.",
                ["historyWithheld"] = "Einige frühere Ergebnisse konnten nicht überprüft werden. Die zugehörigen Protokolldaten sind ausgeblendet und Ihre Anfrage wurde zur Nachverfolgung durch das Datenschutzteam markiert.",
                ["recipientEmail"] = "Bestätigte E-Mail-Adresse",
                ["refTest"] = "RefTest-Datensatz",
                ["participantGroup"] = "Teilnehmergruppe {0}",
                ["membershipConfirmed"] = "Zuletzt vom Personal bestätigt",
                ["membershipExpiry"] = "Ablaufdatum",
                ["membershipStatus"] = "Mitgliedschaftsstatus",
                ["membershipActive"] = "Aktiv",
                ["membershipExpired"] = "Abgelaufen und zur Löschung vorgemerkt",
                ["firstName"] = "Vorname",
                ["lastName"] = "Nachname",
                ["email"] = "E-Mail-Adresse",
                ["numberOfQuestions"] = "Anzahl der Fragen",
                ["maxTimeInMinutes"] = "Zeitlimit (Minuten)",
                ["createdAt"] = "Erstellt am",
                ["startedAt"] = "Gestartet am",
                ["completedAt"] = "Abgeschlossen am",
                ["expiredAt"] = "Abgelaufen am",
                ["questionScore"] = "Fragenpunktzahl",
                ["answerScore"] = "Antwortpunktzahl",
                ["answerTotal"] = "Antworten insgesamt",
                ["percentage"] = "Prozentsatz",
                ["language"] = "Sprache",
                ["privacyNoticeVersion"] = "Version des Datenschutzhinweises",
                ["privacyNoticeAcceptedAt"] = "Datenschutzhinweis akzeptiert am",
                ["scheduledAt"] = "Geplant für",
                ["events"] = "Aufbewahrter Audit-Verlauf",
                ["eventType"] = "Ereignistyp",
                ["event.RefTestCreated"] = "Erstellt",
                ["event.RefTestDetailsUpdated"] = "Teilnehmerdaten aktualisiert",
                ["event.RefTestConfigurationUpdated"] = "Konfiguration aktualisiert",
                ["event.RefTestNotificationSettingsUpdated"] = "Benachrichtigungseinstellungen aktualisiert",
                ["event.RefTestTimeExtended"] = "Zeit verlängert",
                ["event.RefTestSoftReset"] = "RefTest zurückgesetzt",
                ["event.RefTestStarted"] = "Gestartet",
                ["event.RefTestPrivacyNoticeAccepted"] = "Datenschutzhinweis akzeptiert",
                ["event.RefTestPrivacyNoticeAcknowledged"] = "Kenntnisnahme eines späteren Datenschutzhinweises bestätigt",
                ["noticeLanguage"] = "Sprache des Datenschutzhinweises",
                ["noticeStartedAt"] = "Prüfungsbeginn mit diesem Hinweis",
                ["noticeHistoryWithheld"] = "Einige Angaben zu den Hinweisen erfordern eine gesonderte Identitätsprüfung.",
                ["event.RefTestCompleted"] = "Abgeschlossen",
                ["event.RefTestApproved"] = "Genehmigt",
                ["event.RefTestRejected"] = "Abgelehnt",
                ["event.RefTestExpired"] = "Abgelaufen",
                ["event.RefTestDeleted"] = "Gelöscht",
                ["event.RefTestAnonymized"] = "Personenbezogene Daten anonymisiert",
                ["event.RefTestRevived"] = "Reaktiviert",
                ["event.RefTestInvitationSent"] = "Einladung gesendet",
                ["event.RefTestResultsSent"] = "Ergebnisse gesendet",
                ["event.RefTestTokenRegenerated"] = "Einladungstoken erneuert",
                ["event.RefTestHardReset"] = "RefTest vollständig zurückgesetzt",
                ["timestamp"] = "Erfasst am",
                ["actor"] = "Ausgeführt von",
                ["actorEmail"] = "E-Mail des Akteurs",
                ["actorParticipant"] = "Teilnehmer",
                ["actorVerifiedParticipant"] = "Verifizierter Teilnehmer",
                ["actorSystem"] = "System",
                ["actorStaff"] = "Mitarbeiter",
                ["actorOther"] = "Sonstige",
                ["details"] = "Ereignisdetails",
                ["archived"] = "Archiviert",
                ["redactedAt"] = "Details geschwärzt am",
                ["yes"] = "Ja",
                ["no"] = "Nein",
                ["notRecorded"] = "Nicht erfasst",
                ["noDetails"] = "Keine Ereignisdetails aufbewahrt",
                ["detail.title"] = "RefTest-Titel",
                ["detail.firstName"] = "Vorname",
                ["detail.lastName"] = "Nachname",
                ["detail.email"] = "E-Mail-Adresse",
                ["detail.numberOfQuestions"] = "Anzahl der Fragen",
                ["detail.maxTimeInMinutes"] = "Zeitlimit (Minuten)",
                ["detail.sendInvitationsAutomatically"] = "Einladungen automatisch versenden",
                ["detail.sendResultsAutomatically"] = "Ergebnisse automatisch versenden",
                ["detail.requiresApproval"] = "Genehmigung erforderlich",
                ["detail.questionPoolCount"] = "Fragenpoolgröße",
                ["detail.additionalMinutes"] = "Zusätzliche Zeit (Minuten)",
                ["detail.tokenRegenerated"] = "Einladungstoken erneuert",
                ["detail.noticeVersion"] = "Version des Datenschutzhinweises",
                ["detail.questionScore"] = "Fragenpunktzahl",
                ["detail.answerScore"] = "Antwortpunktzahl",
                ["detail.answerTotal"] = "Antworten insgesamt",
                ["detail.percentage"] = "Punktzahl in Prozent",
                ["detail.startReason"] = "Startgrund",
                ["detail.reason"] = "Grund",
                ["detail.old"] = "Vorheriger Wert",
                ["detail.new"] = "Neuer Wert",
                ["detail.oldValue"] = "Vorheriger Wert",
                ["detail.newValue"] = "Neuer Wert",
                ["part"] = "Teil {0} von {1}",
                ["continued"] = "Fortsetzung",
                ["version"] = "Version",
                ["page"] = "Seite",
                ["of"] = "von",
                ["footer"] = "RefTest Management — Export personenbezogener Daten"
            }
        };
    }

    private static Dictionary<string, Dictionary<string, string>> InitializePdfReportTranslations()
    {
        return new Dictionary<string, Dictionary<string, string>>
        {
            ["en"] = new()
            {
                ["Report"] = "RefTest Report",
                ["Version"] = "Version",
                ["Title"] = "Title",
                ["First Name"] = "First Name",
                ["Last Name"] = "Last Name",
                ["Started At"] = "Started At",
                ["Completed At"] = "Completed At",
                ["Duration"] = "Duration",
                ["Language"] = "Language",
                ["Q Score"] = "Q Score",
                ["Q Total"] = "Q Total",
                ["A Score"] = "A Score",
                ["A Total"] = "A Total",
                ["Percentage"] = "%",
                ["Passed"] = "Passed",
                ["Yes"] = "Yes",
                ["No"] = "No",
                ["Generated"] = "Generated",
                ["Total RefTests"] = "Total RefTests",
                ["Page"] = "Page",
                ["of"] = "of"
            },
            ["nl"] = new()
            {
                ["Report"] = "RefTest Rapport",
                ["Version"] = "Versie",
                ["Title"] = "Titel",
                ["First Name"] = "Voornaam",
                ["Last Name"] = "Achternaam",
                ["Started At"] = "Gestart Op",
                ["Completed At"] = "Voltooid Op",
                ["Duration"] = "Duur",
                ["Language"] = "Taal",
                ["Q Score"] = "Vraag Score",
                ["Q Total"] = "Vraag Totaal",
                ["A Score"] = "Antwoord Score",
                ["A Total"] = "Antwoord Totaal",
                ["Percentage"] = "%",
                ["Passed"] = "Geslaagd",
                ["Yes"] = "Ja",
                ["No"] = "Nee",
                ["Generated"] = "Gegenereerd",
                ["Total RefTests"] = "Totaal RefTests",
                ["Page"] = "Pagina",
                ["of"] = "van"
            },
            ["fr"] = new()
            {
                ["Report"] = "Rapport RefTest",
                ["Version"] = "Version",
                ["Title"] = "Titre",
                ["First Name"] = "Prénom",
                ["Last Name"] = "Nom",
                ["Started At"] = "Commencé",
                ["Completed At"] = "Terminé",
                ["Duration"] = "Durée",
                ["Language"] = "Langue",
                ["Q Score"] = "Score Questions",
                ["Q Total"] = "Total Questions",
                ["A Score"] = "Score Réponses",
                ["A Total"] = "Total Réponses",
                ["Percentage"] = "%",
                ["Passed"] = "Réussi",
                ["Yes"] = "Oui",
                ["No"] = "Non",
                ["Generated"] = "Généré",
                ["Total RefTests"] = "RefTests Totales",
                ["Page"] = "Page",
                ["of"] = "de"
            },
            ["de"] = new()
            {
                ["Report"] = "RefTest Bericht",
                ["Version"] = "Version",
                ["Title"] = "Titel",
                ["First Name"] = "Vorname",
                ["Last Name"] = "Nachname",
                ["Started At"] = "Gestartet",
                ["Completed At"] = "Abgeschlossen",
                ["Duration"] = "Dauer",
                ["Language"] = "Sprache",
                ["Q Score"] = "Fragen Punkte",
                ["Q Total"] = "Fragen Gesamt",
                ["A Score"] = "Antworten Punkte",
                ["A Total"] = "Antworten Gesamt",
                ["Percentage"] = "%",
                ["Passed"] = "Bestanden",
                ["Yes"] = "Ja",
                ["No"] = "Nein",
                ["Generated"] = "Erstellt",
                ["Total RefTests"] = "Gesamt RefTests",
                ["Page"] = "Seite",
                ["of"] = "von"
            }
        };
    }

    private static Dictionary<string, Dictionary<string, string>> InitializeReportColumnTranslations()
    {
        return new Dictionary<string, Dictionary<string, string>>
        {
            ["en"] = new()
            {
                ["Title"] = "Title",
                ["First Name"] = "First Name",
                ["Last Name"] = "Last Name",
                ["Started At"] = "Started At",
                ["Completed At"] = "Completed At",
                ["Duration"] = "Duration",
                ["Language"] = "Language",
                ["Question Score"] = "Question Score",
                ["Question Total"] = "Question Total",
                ["Answer Score"] = "Answer Score",
                ["Answer Total"] = "Answer Total",
                ["Percentage"] = "Percentage",
                ["Passed"] = "Passed",
                ["LanguageInstruction"] = "Select language"
            },
            ["nl"] = new()
            {
                ["Title"] = "Titel",
                ["First Name"] = "Voornaam",
                ["Last Name"] = "Achternaam",
                ["Started At"] = "Gestart Op",
                ["Completed At"] = "Voltooid Op",
                ["Duration"] = "Duur",
                ["Language"] = "Taal",
                ["Question Score"] = "Vraag Score",
                ["Question Total"] = "Vraag Totaal",
                ["Answer Score"] = "Antwoord Score",
                ["Answer Total"] = "Antwoord Totaal",
                ["Percentage"] = "Percentage",
                ["Passed"] = "Geslaagd",
                ["LanguageInstruction"] = "Selecteer taal"
            },
            ["fr"] = new()
            {
                ["Title"] = "Titre",
                ["First Name"] = "Prénom",
                ["Last Name"] = "Nom",
                ["Started At"] = "Commencé À",
                ["Completed At"] = "Terminé À",
                ["Duration"] = "Durée",
                ["Language"] = "Langue",
                ["Question Score"] = "Score Questions",
                ["Question Total"] = "Total Questions",
                ["Answer Score"] = "Score Réponses",
                ["Answer Total"] = "Total Réponses",
                ["Percentage"] = "Pourcentage",
                ["Passed"] = "Réussi",
                ["LanguageInstruction"] = "Sélectionner la langue"
            },
            ["de"] = new()
            {
                ["Title"] = "Titel",
                ["First Name"] = "Vorname",
                ["Last Name"] = "Nachname",
                ["Started At"] = "Gestartet Um",
                ["Completed At"] = "Abgeschlossen Um",
                ["Duration"] = "Dauer",
                ["Language"] = "Sprache",
                ["Question Score"] = "Fragen-Punktzahl",
                ["Question Total"] = "Fragen Gesamt",
                ["Answer Score"] = "Antworten-Punktzahl",
                ["Answer Total"] = "Antworten Gesamt",
                ["Percentage"] = "Prozentsatz",
                ["Passed"] = "Bestanden",
                ["LanguageInstruction"] = "Sprache wählen"
            }
        };
    }
}
