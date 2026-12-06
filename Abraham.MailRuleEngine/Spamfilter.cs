using Abraham.Mail;
using Abraham.ProgramSettingsManager;
using MailKit;
using Microsoft.Extensions.Caching.Memory;
using MimeKit;
using MimeKit.Text;
using Newtonsoft.Json;
using Org.BouncyCastle.Crypto.Digests;
using System.Data;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

[assembly: InternalsVisibleTo("Abraham.MailRuleEngine.Tests")]

namespace Abraham.MailRuleEngine;

/// <summary>
/// MAIL FILTERING AND SPAM DETECTION ENGINE
/// 
/// This is the business logic for Spamfilter implementation.
/// 
/// 
/// FUNCTIONING
/// 
/// Its able to classify any given email by a set of rules.
/// Rules are basic now. They are three lists and some fixed rules.
/// The lists are: 
///     - a sender white list
///     - a sender black list 
///     - a subject black list
/// 
/// The rules are processed in the following order.
/// An email is spam, when:
///     - if the sender contains one of the sender blacklist words (you can whitelist all senders of a domain, e.g. "@mydomain.com")
///     - if more than half of the subject characters are non-latin (hard coded)
///     - if the sender email address contains more than a given number of special characters (configurable)
///     - if the sender address without punctuation contains more than a given number of special characters (configurable)
///     - if the subject contains one of the subject blacklist words
///
/// 
/// AUTHOR
/// Written by Oliver Abraham, mail@oliver-abraham.de
/// 
/// 
/// INSTALLATION AND CONFIGURATION
/// See README.md in the project root folder.
/// 
/// 
/// LICENSE
/// This project is licensed under Apache license.
/// 
/// 
/// SOURCE CODE
/// https://www.github.com/OliverAbraham/Spamfilter
/// </summary>
/// 
public class Spamfilter
{
    #region ------------- Properties ----------------------------------------------------------
    public Configuration Configuration { get; set; } = new Configuration();
    
    public class Blocking
    {
        public DateTime Date    { get; set; }
        public string   Address { get; set; }
    }

    public List<Blocking> BlockedSenders { get; set; } = new();
    public List<string> ProcessedEmails { get; set; } = new();
    #endregion



    #region ------------- Fields --------------------------------------------------------------
    internal class AccountDTO
    {
        public MailAccount        Account                    { get; init; }
        public IImapClient        Client                     { get; init; }
        public List<IMailFolder>? Folders                    { get; set; } = null;
        public IMailFolder?       InboxFolder                { get; set; } = null;
        public IMailFolder?       JunkFolder                 { get; set; } = null;
        public IMailFolder?       JunkFolderBlockSenderName  { get; set; } = null;
        public IMailFolder?       JunkFolderBlockSenderEmail { get; set; } = null;

        public AccountDTO(MailAccount account, IImapClient client)
        {
            Account = account;
            Client = client;
        }
    }

    private Action<string>           _errorLogger          = delegate(string message){};
    private Action<string>           _warningLogger        = delegate(string message){};
    private Action<string>           _infoLogger           = delegate(string message){};
    private Action<string>           _debugLogger          = delegate(string message){};
    private SpamhausResolver?        _spamhausResolver     = null;
    private Regex                    _ipAddressRegex       = new Regex(@"\[\b\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}\b\]");
    #endregion



    #region ------------- Init ----------------------------------------------------------------
    public Spamfilter()
    {
    }
    #endregion



    #region ------------- Methods -------------------------------------------------------------
    public Spamfilter UseLogger(Action<string> errorLogger, Action<string> warningLogger, Action<string> infoLogger, Action<string> debugLogger)
    {
        _errorLogger   = errorLogger;
        _warningLogger = warningLogger;
        _infoLogger    = infoLogger;
        _debugLogger   = debugLogger;
        return this;
    }

    public Spamfilter UseConfiguration(Configuration configuration)
    {
        Configuration = configuration;
        return this;
    }

    public Spamfilter LoadConfigurationFromFile(string filename)
    {
        Configuration = new ProgramSettingsManager<Configuration>()
            .UseFullPathAndFilename(filename)
            .Load()
            .Data;
        return this;
    }

    public Spamfilter InitSpamhausResolver()
    {
        InitResolver();
        return this;
    }

    public Spamfilter CheckAllRules()
    {
        try
        {
            CheckAllRules_internal();
        }
        catch (Exception ex) 
        {
            _errorLogger($"Error with the imap server: {ex}");
        }
        return this;
    }

    public void ForgetAlreadyProcessedEmails()
    {
        ProcessedEmails.Clear();
    }
    #endregion



    #region ------------- Implementation ------------------------------------------------------
    private void CheckAllRules_internal()
    {
        if (Configuration.MailAccounts is null)
            return;

        foreach(var mailAccount in Configuration.MailAccounts)
            Check(mailAccount);
    }

    private void Check(MailAccount account)
    {
        _debugLogger($"Checking account '{account.Name}'");
        AccountDTO? dto = null;

        try
        {
            dto = OpenPostbox(account);
            if (dto is null)
                throw new Exception("cannot open postbox");
            if (dto.Client is null)
                throw new Exception("cannot open postbox");

            ReadInstructionFolder(dto, dto.JunkFolderBlockSenderEmail, "domain");
            ReadInstructionFolder(dto, dto.JunkFolderBlockSenderName , "name");
            ReadInbox(dto);
        }
        catch (Exception ex)
        {
            _errorLogger($"Spamcheck could NOT be done for postbox {account.Name}. More info: {ex}");
        }
        finally
        {
            if (dto is not null && dto.Client is not null)
                ClosePostbox(dto.Client);
        }
    }

    private void ReadInstructionFolder(AccountDTO? dto, IMailFolder? folder, string whatToBlock)
    {
        if (folder is null)
            return;
        var emails = dto.Client.GetUnreadMessagesFromFolder(folder).ToList();
        if (!emails.Any())
        {
            _debugLogger($"no instructions in folder '{folder?.Name}'");
            return;
        }

        foreach (var email in emails)
        {
            var from = (MimeKit.MailboxAddress)(email?.Msg?.From?.First());
            var selector = (whatToBlock == "domain") ? from.Domain : from.Name;
            if (string.IsNullOrWhiteSpace(selector))
                continue;
            _infoLogger($"Found instruction: In future, block senders by {whatToBlock} '{selector}'");

            if (!Configuration.GeneralSpamfilterSettings.SenderBlacklist.Contains(selector))
                Configuration.GeneralSpamfilterSettings.SenderBlacklist = Configuration.GeneralSpamfilterSettings.SenderBlacklist.Append(selector).ToArray();

            if (whatToBlock == "domain")
                dto.Client.MarkAsRead(email, dto.JunkFolderBlockSenderEmail);
            else
                dto.Client.MarkAsRead(email, dto.JunkFolderBlockSenderName);
        }
    }

    private void ReadInbox(AccountDTO? dto)
    {
        if (dto.InboxFolder is null)
            return;
        var emails = dto.Client.GetUnreadMessagesFromFolder(dto.InboxFolder).ToList();
        if (!emails.Any())
        {
            _debugLogger("no new emails");
            return;
        }

        CheckAllEmails(emails, dto);
    }

    private void CheckAllEmails(List<Message> emails, AccountDTO dto)
    {
        var count = 0;

        foreach (var email in emails)
            count += CheckEmail(email, dto);

        if (count == 0)
            _debugLogger("no unprocessed emails");
    }

    private int CheckEmail(Message email, AccountDTO dto)
    {
        if (WeAlreadyCheckedThis(email, Configuration.ReCheckEveryUnreadMessage))
            return 0;

        foreach (var rule in dto.Account.Rules)
        {
            var oneActionWasDone = CheckRule(rule, email, dto);
            
            if (rule.StopAfterAction && oneActionWasDone)
            {
                _debugLogger($"    Stopping rule execution");
                break;
            }
        }
        return 1;
    }

    private bool CheckRule(Rule rule, Message email, AccountDTO dto)
    {
        var oneActionWasDone = ProcessGeneralRule(rule, email, dto);

        if (!oneActionWasDone)
            _debugLogger(FormatResult("OK", rule, email, "", ""));

        return oneActionWasDone;
    }

    private string FormatResult(string actionCode, Rule rule, Message email, string action, string reasons)
    {
        if (reasons.Contains("mail is SPAM"))
            actionCode = "SPAM";

        return $"    - {FormatActionCode(actionCode)}: {FormatEmail(email)}   {FormatRule(rule)}   {FormatComment(action, reasons)}";
    }

    private string FormatActionCode(string actionCode)
    {
        return actionCode.PadRight(9).Substring(0,9);
    }

    private string FormatEmail(Message email)
    {
        var date    = email.Msg.Date   .ToLocalTime().ToString("dd.MM.yyyy  HH:mm:ss");
        var from    = email.Msg.From   .ToString().PadRight(40).Substring(0,40);
        var subject = email.Msg.Subject.ToString().PadRight(60).Substring(0,60);
        return $"{date,-22}    {from,-40}     {subject,-40}";
    }

    private string FormatRule(Rule rule)
    {
        return "Rule: " + rule.Name.PadRight(30).Substring(0,30);
    }

    private string FormatComment(string action, string reasons)
    {
        var comments = action;
        if (!string.IsNullOrWhiteSpace(reasons))
            comments += $", because {reasons}";
        return comments;
    }
    #endregion



    #region ------------- General rule ------------------------------------------------------------
    internal bool ProcessGeneralRule(Rule rule, Message email, AccountDTO dto)
    {
        var ipAddresses   = ExtractReceivedFromIPAddresses(email);
        (var senderName, var senderAddress) = SplitSenderFrom(email.Msg.From.ToString());
        var receiver      = email.Msg.To.ToString();
        var subject       = email.Msg.Subject ?? "";
        var body          = email.Msg.GetTextBody(TextFormat.Html)
                         ?? email.Msg.GetTextBody(TextFormat.Text)
                         ?? email.Msg.GetTextBody(TextFormat.Plain)
                         ?? "";
        var headers       = email.Msg.Headers.Select(x => x.Value.ToLower()).ToList();
        var allHeaders    = string.Join(' ', headers);
        var reasons       = "";

        if (rule.IfMailIsSpam)
            if (!MailContainsSpam(rule, ipAddresses, senderName, senderAddress, subject, body, ref reasons))
                return false;

        if (!MailContainsOneOfTheWordInList(rule.IfMailWasSentBy, senderAddress, "sender", ref reasons))
            return false;

        if (!MailContainsOneOfTheWordInList(rule.IfMailWasSentTo, receiver, "receiver", ref reasons))
            return false;

        if (!MailContainsOneOfTheWordInList(rule.IfMailContainsWordsInHeader, allHeaders, "header", ref reasons))
            return false;

        if (!MailContainsOneOfTheWordInList(rule.IfMailContainsWordsInSubject, subject, "subject", ref reasons))
            return false;

        if (!MailContainsOneOfTheWordInList(rule.IfMailContainsWordsInBody, body, "body", ref reasons))
            return false;

        if (reasons == "")
            reasons = ", the rule has no condition";
        reasons = reasons.TrimStart(new char[] { ',', ' ' });

        var oneActionWasDone = ExecuteAllRuleActions(rule, email, dto, reasons);
        return oneActionWasDone;
    }

    /// <summary>
    /// Splits a string containing a typical sender information in format ["john doe" <johndoe@outlook.com>]
    /// It will return the tuple ("john doe", "johndoe@outlook.com")
    /// </summary>
    private (string, string) SplitSenderFrom(string from)
    {
        int posFirstQuotationMark = from.IndexOf('"');
        if (posFirstQuotationMark < 0)
            return (from,from);

        int posSecondQuotationMark = from.IndexOf('"', posFirstQuotationMark+2);
        if (posSecondQuotationMark < 0)
            return (from,from);

        int posFirstBracket = from.IndexOf('<', posSecondQuotationMark+1);
        if (posFirstBracket < 0)
            return (from,from);

        int posSecondBracket = from.IndexOf('>', posFirstBracket+2);
        if (posSecondBracket < 0)
            return (from,from);

        var name  = from.Substring(posFirstQuotationMark+1, (posSecondQuotationMark-posFirstQuotationMark-1));
        var email = from.Substring(posFirstBracket+1, (posSecondBracket-posFirstBracket-1));
        return (name, email);
    }

    private bool MailContainsOneOfTheWordInList(List<string> wordList, string part, string partName, ref string reasons)
    {
        if (wordList is null || wordList.Count == 0)
            return true;
        
        var found = "";
        foreach(var word in wordList)
        {
            if (part.ToLower().Contains(word.ToLower()))
            {
                found = $", contains '{word.ToLower()}' in {partName}";
                reasons += found;
                return true;
            }
        }
        return false;
    }

    private bool MailContainsSpam(Rule rule, List<IPAddress> ipAddresses, string senderName,
                                  string senderAddress, string subject, string body, ref string reasons)
    {
        if (rule.BlockSenderAddress)
            if (AddressIsBlocked(senderAddress))
                return true;

        var specificSettingsAreSetForThisAccount =
            rule.SpamfilterSettings is not null &&
            !string.IsNullOrWhiteSpace(rule.SpamfilterSettings.SpecialCharacterWhitelist);

        var spamfilterSettings = specificSettingsAreSetForThisAccount
            ? rule.SpamfilterSettings
            : Configuration.GeneralSpamfilterSettings;

        if (spamfilterSettings is null)
        {
            _errorLogger($"Cannot do spam check. No spamfiler rules are set!");
            return false;
        }

        if (spamfilterSettings is null)
        {
            _errorLogger($"Cannot do spam check. No general spamfiler rules are set!");
            return false;
        }

        var classification = ClassifyEmail(ipAddresses, subject, body, senderName, senderAddress, spamfilterSettings);
        
        WriteAiTrainingFile(subject, body, senderName, senderAddress, classification.EmailIsSpam ? "SPAM" : "OK");

        if (classification.EmailIsSpam)
        {
            reasons += $"mail is SPAM ({classification.Reason})";
            if (rule.BlockSenderAddress)
                BlockAddress(senderAddress, rule.BlockTimeInDays);
            return true;
        }
        return false;
    }

    private bool AddressIsBlocked(string senderAddress)
    {
        var entry = BlockedSenders.LastOrDefault(x => x.Address == senderAddress);
            
        bool senderIsBlocked = (entry is not null && entry.Date > DateTime.Now);

        return senderIsBlocked;
    }
    
    private void BlockAddress(string senderAddress, int blockTimeInDays)
    {
        var entry = BlockedSenders.LastOrDefault(x => x.Address == senderAddress);
        if (entry is null)
        {
            entry = new Blocking { Address = senderAddress, Date = DateTime.Now.AddDays(blockTimeInDays) };
            BlockedSenders.Add(entry);

            _infoLogger($"    - Sender '{senderAddress}' will be blocked now for {blockTimeInDays} days, until {entry.Date}");
        }
        else
        {
            entry.Date = DateTime.Now.AddDays(blockTimeInDays);
           _infoLogger($"    - Sender '{senderAddress}' was already blocked, block time extended for another {blockTimeInDays} days, until {entry.Date}");
        }
    }

    private void WriteAiTrainingFile(string subject, string body, string senderName, string senderAddress, string classification)
    {
        if (string.IsNullOrWhiteSpace(Configuration.AiEngineTrainingFileName))
            return;
        var dto = new TrainingFileRow {
            Subject        = subject,
            Body           = body,
            SenderName     = senderName,
            SenderAddress  = senderAddress,
            Classification = classification
        };
        var dtoAsJson = JsonConvert.SerializeObject(dto);
        File.AppendAllText(Configuration.AiEngineTrainingFileName, dtoAsJson + ",\n");
    }

    private List<IPAddress> ExtractReceivedFromIPAddresses(Message email)
    {
        var results = new List<IPAddress>();

        var receivedHeaders = email.Msg.Headers.Where(x => x.Id == MimeKit.HeaderId.Received);
        var senderReceivedHeaders = receivedHeaders.Select(x => x.GetValue(Encoding.UTF8)).ToList();

        foreach(var header in senderReceivedHeaders)
        {
            var ip = ExtractIpAddressFromHeader(header);
            if (ip is not null)
                results.Add(ip);
        }

        return results;
    }

    private IPAddress? ExtractIpAddressFromHeader(string header)
    {
        var matches = _ipAddressRegex.Matches(header);
        if (matches is null || !matches.Any())
            return null;

        var firstMatch = matches.First().Value;
        var ipString = firstMatch.TrimStart('[').TrimEnd(']');
        if (IPAddress.TryParse(ipString, out var ipAddress))
            return ipAddress;
        else
            return null; 
    }
    #endregion



    #region ------------- Cache of already checked Emails -----------------------------------------
    private bool WeAlreadyCheckedThis(Message email, bool recheckEveryUnreadMessage)
    {
        // Firstly we check if we've already processed this message
        if (!recheckEveryUnreadMessage)
        {
            // We build a unique ID to recognize previously checked emails.
            // In case the imap server doesn't give us an id, we take the date.
            var id = email.Msg.MessageId ?? email.Msg.Date.ToLocalTime().ToString(); 

            if (ProcessedEmails.Contains(id))
                return true;
            ProcessedEmails.Add(id);

            while (ProcessedEmails.Count > 10000)
                ProcessedEmails.RemoveAt(0);
        }
        return false;
    }
    #endregion



    #region ------------- Rule actions ------------------------------------------------------------
    private bool ExecuteAllRuleActions(Rule rule, Message email, AccountDTO dto, string reasons)
    {
        if (rule.Actions is null)
            return false;

        bool oneActionWasDone = false;

        foreach(var action in rule.Actions)
            oneActionWasDone |= ExecuteRuleAction(action, rule, email, dto, reasons);

        return oneActionWasDone;
    }

    private bool ExecuteRuleAction(FilterAction action, Rule rule, Message email, AccountDTO dto, string reasons)
    {
        if (action.Type == FilterActionType.MoveToFolder) 
            return MoveEmailToFolder(action, rule, email, dto, reasons);

        if (action.Type == FilterActionType.Forward) 
            return ForwardEmail(action, rule, email, dto, reasons);

        if (action.Type == FilterActionType.MarkAsRead) 
            return MarkAsRead(action, rule, email, dto, reasons);

        return false;
    }

    private bool MoveEmailToFolder(FilterAction action, Rule rule, Message email, AccountDTO dto, string reasons)
    {
        if (action?.Folder is null)
        {
            _errorLogger($"Cannot move the email, because no folder was given. Please check your rule action.");
            return false;
        }
        
        if (dto.Folders is null)
        {
            _errorLogger($"Cannot move the email, Mailbox doesn't seem to contain any folder. Please check your mailbox.");
            return false;
        }
        
        if (dto.InboxFolder is null)
        {
            _errorLogger($"Cannot move the email, the inbox folder name wasn't set. Please check your account settings.");
            return false;
        }        
        
        try
        {
            IMailFolder? folder = GetFolderByNameIncludingSubfolders(action, dto);
            if (folder is null)
                throw new Exception();

            dto.Client.MoveEmailToFolder(email, dto.InboxFolder, folder);
            _infoLogger(FormatResult("MOVED", rule, email, $"moved to folder '{folder}'", reasons));
            return true;
        }
        catch (Exception ex) 
        {
            _errorLogger($"Cannot move the email, because the folder named '{action.Folder}' does not exist. Please check your rule action. More info: {ex}");
            throw;
        }
    }

    private static IMailFolder GetFolderByNameIncludingSubfolders(string name, AccountDTO dto)
    {
        return GetFolderByNameIncludingSubfolders(new FilterAction(){ Folder = name }, dto);
    }

    private static IMailFolder GetFolderByNameIncludingSubfolders(FilterAction action, AccountDTO dto)
    {
        var folderNames = action.Folder.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        IMailFolder? folder = dto.Client.GetFolderByName(dto.Folders, folderNames[0]);

        foreach (var folderName in folderNames.Skip(1))
        {
            folder = folder?.GetSubfolders(false).FirstOrDefault(subfolder => subfolder.Name == folderName);
            if (folder is null)
                break;
        }

        return folder;
    }

    private bool ForwardEmail(FilterAction action, Rule rule, Message email, AccountDTO dto, string reason)
    {
        if (string.IsNullOrWhiteSpace(action.Receiver))
        {
            _errorLogger($"Cannot forward the email, because no receiver was set. Please check your rule action.");
            return false;
        }
        
        try
        {
		    var _client = new Abraham.Mail.SmtpClient()
			    .UseHostname(dto.Account.SmtpServer)
                .UsePort(dto.Account.SmtpPort)
			    .UseSecurityProtocol(Security.Ssl)
			    .UseAuthentication(dto.Account.SmtpUsername, dto.Account.SmtpPassword)
			    .Open();

            var subject       = email.Msg.Subject ?? "";
            var htmlBody      = email.Msg.GetTextBody(TextFormat.Html);
            var textBody      = email.Msg.GetTextBody(TextFormat.Text);
            var plainBody     = email.Msg.GetTextBody(TextFormat.Plain);
            var attachments   = email.Msg.Attachments.ToList();

            var mimeMessage = new MimeMessage();
            mimeMessage.From.Add(new MailboxAddress(dto.Account.Name, dto.Account.Name));
            mimeMessage.To.Add(new MailboxAddress(action.Receiver, action.Receiver));
            mimeMessage.Subject = "FW: " + subject;
            
            var builder = new BodyBuilder();
            if (!string.IsNullOrWhiteSpace(htmlBody))
                builder.HtmlBody = htmlBody;
            if (!string.IsNullOrWhiteSpace(textBody))
                builder.TextBody = textBody;
            else if (!string.IsNullOrWhiteSpace(plainBody))
                builder.TextBody = plainBody;

            attachments?.ForEach(delegate (MimeEntity x)
            {
                builder.Attachments.Add(x);
            });
            mimeMessage.Body = builder.ToMessageBody();
            _client.SendEmail(mimeMessage);

            _infoLogger(FormatResult("FORWARDED", rule, email, $"forwarded to '{action.Receiver}'", reason));
            return true;
        }
        catch (Exception ex) 
        {
            _errorLogger($"Cannot move the email, because the folder named '{action.Folder}' does not exist. Please check your rule action. More info: {ex}");
            throw;
        }
    }

    private bool MarkAsRead(FilterAction action, Rule rule, Message email, AccountDTO dto, string reasons)
    {
        try
        {
            dto.Client.MarkAsRead(email, dto.InboxFolder);
            _infoLogger(FormatResult("MARKEDREAD", rule, email, $"marked as read", reasons));
            return true;
        }
        catch (Exception ex) 
        {
            _errorLogger($"Cannot mark the email as read. More info: {ex}");
            throw;
        }
    }
    #endregion



    #region ------------- IMAP postbox ------------------------------------------------------------
    private AccountDTO OpenPostbox(MailAccount account)
    {
        AccountDTO dto = OpenConnectionToPostbox(account);

        ReadAllFolders(account, dto);

        dto.InboxFolder                = GetFolderByName(account, dto, account.InboxFolderName);
        dto.JunkFolder                 = GetFolderByName(account, dto, account.JunkFolderName);
        dto.JunkFolderBlockSenderName  = GetFolderByNameAndCreateItIfNotExists(account, dto, account.JunkFolderName + "\\" + "BlockSenderName");
        dto.JunkFolderBlockSenderEmail = GetFolderByNameAndCreateItIfNotExists(account, dto, account.JunkFolderName + "\\" + "BlockSenderEmail");

        return dto;
    }

    private AccountDTO OpenConnectionToPostbox(MailAccount account)
    {
        AccountDTO? dto = null;
        try
        {
            var client = new ImapClient()
                .UseHostname(account.ImapServer)
                .UsePort(account.ImapPort)
                .UseSecurityProtocol(Security.Ssl)
                .UseAuthentication(account.Username, account.Password)
                .Open();
            if (client is null)
            {
                _errorLogger($"Error opening the connection to postbox {account.ImapServer}.");
                throw new Exception();
            }
            dto = new AccountDTO(account, client);
        }
        catch (Exception ex)
        {
            _errorLogger($"Error opening the connection to postbox {account.ImapServer}. More Info: {ex}");
            throw;
        }

        return dto;
    }

    private void ReadAllFolders(MailAccount account, AccountDTO dto)
    {
        try
        {
            dto.Folders = dto.Client?.GetAllFolders()?.ToList();
            if (dto.Folders is null)
                throw new Exception();
        }
        catch (Exception ex)
        {
            _errorLogger($"Error opening the connection to postbox {account.ImapServer}. More Info: {ex}");
            throw;
        }
    }

    private IMailFolder? GetFolderByName(MailAccount account, AccountDTO dto, string name)
    {
        IMailFolder? folder = null;
        try
        {
            folder = dto.Client?.GetFolderByName(dto.Folders, name);
            if (folder is null)
                throw new Exception(FormatErrorMessage(name, dto.Folders));
        }
        catch (Exception)
        {
            _errorLogger(FormatErrorMessage(name, dto.Folders));
            throw;
        }
        return folder;
    }

    private IMailFolder? GetFolderByNameAndCreateItIfNotExists(MailAccount account, AccountDTO dto, string name)
    {
        IMailFolder? folder = null;
        try
        {
            var folderCreated = false;
            try
            {
                folder = GetFolderByNameIncludingSubfolders(name, dto);
                if (folder is null)
                {
                    dto.Client?.CreateFolder(name);
                    folderCreated = true;
                }
            }
            catch (Exception ex)
            {
                dto.Client?.CreateFolder(name);
                folderCreated = true;
            }

            if (folderCreated)
            {
                dto.Folders = dto.Client?.GetAllFolders()?.ToList();
                folder = GetFolderByNameIncludingSubfolders(name, dto);

                if (folder is null)
                    throw new Exception(FormatErrorMessage(name, dto.Folders));
            }
        }
        catch (Exception ex)
        {
            _errorLogger(FormatErrorMessage(name, dto.Folders));
            throw;
        }

        return folder;
    }

    private static string FormatErrorMessage(string name, List<IMailFolder> folders)
    {
        var allImapFolders = string.Join(',', folders.Select(x => x.Name));
        return $"Error getting the folder named '{name}' from your imap server. Existing folders are: {allImapFolders}";
    }

    private void ClosePostbox(IImapClient? client)
    {
        client?.Close();
    }
    #endregion



    #region ------------- Spam filter -------------------------------------------------------------
    private Classification ClassifyEmail(List<IPAddress> senderIpAddresses, string subject, string body, string senderName, string senderEMail, SpamfilterSettings settings)
    {
        if (settings == null)
            throw new ArgumentNullException(nameof(settings));
        if (subject is null)
            subject = "";
        if (body is null)
            body = "";
        if (senderName is null)
            senderName = "";
        if (senderEMail is null)
            senderEMail = "";

        var senderNameWithoutPunctuation = RemoveAllPunctuationCharactersFrom(senderName);
        var subjectWithoutPunctuation    = RemoveAllPunctuationCharactersFrom(subject);
        var senderEmailAllLower          = senderEMail.ToLower();
        var senderNameAllLower           = senderName.ToLower();
        var senderEmailFormatted         = RemoveAllUmlautsAndAccents(senderEmailAllLower);
        var senderNameFormatted          = RemoveAllUmlautsAndAccents(senderNameAllLower);
        var subjectFormatted             = RemoveAllUmlautsAndAccents(subject.ToLower());

        var score = 0;
        var results = new List<Classification>();

        if (StringContainsNonLatinUnicodeCharacters(senderEMail))
        {
            score++;
            results.Add(new Classification(true, $"Non-latin characters in sender email. They might look like latin! ({senderEMail})"));
        }

        if (StringContainsNonLatinUnicodeCharacters(senderName))
        {
            score++;
            results.Add(new Classification(true, $"Non-latin characters in sender name. They might look like latin! ({senderName})"));
        }

        if (senderName.Contains("1blu") || senderEmailAllLower.Contains("1blu"))
        {
            if (!senderEmailAllLower.Contains(senderNameAllLower))
            {
                score++;
                results.Add(new Classification(true, $"The Sender name and Sender Email are different! Name='{senderNameAllLower}' Email='{senderEmailAllLower}'"));
            }
        }

        foreach(var sender in settings.SenderWhitelist)
        {
            if (senderEmailAllLower.Contains(sender.ToLower()))
                return new Classification(false, $"Sender on whitelist: {senderEMail}");
        }

        if (senderIpAddresses.Any())
        {
            foreach(var ip in senderIpAddresses) 
            {
                (var blacklisted, var list) = IpIsBlacklistedbySpamhaus(ip);
                if (blacklisted)
                {
                    score++;
                    results.Add(new Classification(true, $"Sender IP is blacklisted: {ip} on list {list}"));
                }
            }
        }

        // If more than half of the characters are non-latin, this is spam
        var countTotal              = subject.Length;
        var countNonLatinCharacters = CalculateNonWhiteListCharacterCount(subject, settings);
        if (countNonLatinCharacters > settings.NonLatinCharactersSubjectThreshold)
        {
            score++;
            results.Add(new Classification(true, $"Too many unallowed non-latin characters in subject ({countNonLatinCharacters} of {countTotal}, characters might look normal!)"));
        }

        var specialCharactersSenderEmail = CalculateSpecialCharacterCount(senderEMail, settings);
        if (specialCharactersSenderEmail.Count > settings.SpecialCharactersSenderEmailThreshold)
        {
            score++;
            results.Add(new Classification(true, $"Too many unallowed special characters in sender email ({specialCharactersSenderEmail.Details}, characters might look normal!)"));
        }

        var specialCharactersSenderName1 = CalculateSpecialCharacterCount(senderName, settings);
        if (specialCharactersSenderName1.Count > settings.SpecialCharactersSenderNameThreshold)
        {
            score++;
            results.Add(new Classification(true, $"Too many unallowed special characters in sender name ({specialCharactersSenderName1.Details}, characters might look normal!)"));
        }

        var specialCharactersSenderName2 = CalculateSpecialCharacterCount(senderNameWithoutPunctuation, settings);
        if (specialCharactersSenderName2.Count > settings.SpecialCharactersSenderNameThreshold)
        {
            score++;
            results.Add(new Classification(true, $"Too many unallowed special characters in sender name ({specialCharactersSenderName2.Details}, characters might look normal!)"));
        }

        var specialCharactersSubject1 = CalculateSpecialCharacterCount(subject, settings);
        if (specialCharactersSubject1.Count > settings.SpecialCharactersSubjectThreshold)
        {
            score++;
            results.Add(new Classification(true, $"Too many unallowed special characters in subject ({specialCharactersSubject1.Details}, characters might look normal!)"));
        }

        var specialCharactersSubject2 = CalculateSpecialCharacterCount(subjectWithoutPunctuation, settings);
        if (specialCharactersSubject2.Count > settings.SpecialCharactersSubjectThreshold)
        {
            score++;
            results.Add(new Classification(true, $"Too many unallowed special characters in subject ({specialCharactersSubject2.Details}, characters might look normal!)"));
        }


        foreach (var blacklistWord in settings.SenderBlacklist)
        {
            var blacklistWordFormatted = RemoveAllUmlautsAndAccents(blacklistWord.ToLower());

            if (StringContains(senderNameFormatted, blacklistWordFormatted))
            {
                score++;
                results.Add(new Classification(true, $"Sender name contains a blacklisted word ('{blacklistWordFormatted}' in '{senderNameFormatted}')"));
            }
            if (StringContains(senderEmailFormatted, blacklistWordFormatted))
            {
                score++;
                results.Add(new Classification(true, $"Sender email contains a blacklisted word ('{blacklistWordFormatted}' in '{senderEmailFormatted}')")    );
            }
        }


        if (!string.IsNullOrWhiteSpace(subjectFormatted))
        {
            foreach (var blacklistWord in settings.SubjectBlacklist)
            {
                var blacklistWordFormatted = RemoveAllUmlautsAndAccents(blacklistWord.ToLower());
                if (StringContains(subjectFormatted, blacklistWordFormatted))
                {
                    score++;
                    results.Add(new Classification(true, $"Subject contains a blacklisted word ('{blacklistWordFormatted}' in '{subjectFormatted}')"));
                }
            }
        }


        foreach (var blacklistWord in settings.GeneralBlacklist)
        {
            var blacklistWordFormatted = RemoveAllUmlautsAndAccents(blacklistWord.ToLower());

            if (StringContains(senderNameFormatted, blacklistWordFormatted))
            {
                score++;
                results.Add(new Classification(true, $"Sender name contains a blacklisted word ('{blacklistWordFormatted}' in '{senderNameFormatted}')"));
            }
            if (StringContains(senderEmailFormatted, blacklistWordFormatted))
            {
                score++;
                results.Add(new Classification(true, $"Sender email contains a blacklisted word ('{blacklistWordFormatted}' in '{senderEmailFormatted}')"));
            }
            if (!string.IsNullOrWhiteSpace(subjectFormatted) && 
                StringContains(subjectFormatted, blacklistWordFormatted))
            {
                score++;
                results.Add(new Classification(true, $"Subject contains the blacklisted word ('{blacklistWordFormatted}' in '{subjectFormatted}')"));
            }
        }

        //if (BodyContainsSuspiciousLinks(body, senderEmailAllLower))
        //{
        //    score++;
        //    classificationResults.Add(new Classification(true, $"Body contains suspicious links"));
        //}

        if (score > 0 || results.Any())
        {
            // combine all results into one classification result
            var allExplanations = string.Join("; ", results.Select(r => r.Reason));
            var allResults = $"Score {score} points: {allExplanations}";
            return new Classification(true, allResults);
        }
        return new Classification(false, "");
    }

    //private bool BodyContainsSuspiciousLinks(string body, string senderEmailAllLower)
    //{
    //    if (string.IsNullOrWhiteSpace(body))
    //        return false;
    //
    //    var senderDomain = senderEmailAllLower.Split('@').LastOrDefault();
    //
    //    const string hrefPattern = @"\bhref\s*=\s*(?:""(?<url>[^""]*)""|'(?<url>[^']*)'|(?<url>[^\s>]+))";
    //    foreach (Match match in Regex.Matches(body, hrefPattern, RegexOptions.IgnoreCase))
    //    {
    //        var link = WebUtility.HtmlDecode(match.Groups["url"].Value.Trim());
    //        if (link.StartsWith("//", StringComparison.Ordinal))
    //            link = $"https:{link}";
    //        else if (link.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
    //            link = $"https://{link}";
    //
    //        if (!Uri.TryCreate(link, UriKind.Absolute, out var uri))
    //            continue;
    //
    //        if (uri.Scheme is not ("http" or "https") || string.IsNullOrEmpty(uri.Host))
    //            continue;
    //
    //        var host = uri.Host.TrimEnd('.');
    //        if (!host.EndsWith(senderDomain) &&
    //            !host.EndsWith("googleapis.com") &&
    //            !host.EndsWith("gstatic.com") &&
    //            !host.EndsWith("mailchi.mp"))
    //        {
    //            if (!host.Equals  (senderDomain, StringComparison.OrdinalIgnoreCase) &&
    //                !host.EndsWith(senderDomain, StringComparison.OrdinalIgnoreCase))
    //            {
    //                return true;
    //            }
    //        }
    //    }
    //
    //    return false;
    //}

    private bool StringContains(string text, string part)
    {
        try
        {
            if (part.StartsWith('[') && part.Contains('*') && part.EndsWith(']'))
            {
                var expresion = part.TrimStart('[').TrimEnd(']');
                var parts = expresion.Split(new char[] { '*' });
                var left = parts[0];
                var right = parts[1];
                int posLeft = text.IndexOf(left);
                if (posLeft != -1)
                {
                    int leftLength = posLeft+left.Length;
                    if (leftLength > 0)
                    {
                        int posRight = text.IndexOf(right, leftLength);
                        return posRight != -1;
                    }
                }
                return false;
            }

            return text.Contains(part);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string RemoveAllUmlautsAndAccents(string text)
    {
        return text.Replace("ä", "ae").Replace("ö", "oe").Replace("ü", "ue")
                   .Replace("Ä", "AE").Replace("Ö", "OE").Replace("Ü", "UE")
                   .Replace("ß", "ss")
                   .Replace("á", "a").Replace("à", "a")
                   .Replace("é", "e").Replace("è", "e")
                   .Replace("-", "").Replace("_", "").Replace(" ", "");
    }

    private bool StringContainsNonLatinUnicodeCharacters(string text)
    {
        if (string.IsNullOrEmpty(text))
            return false;

        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(rune))
                continue;
            if (Rune.IsLetter(rune))
                return true;
        }

        return false;
    }

    private static bool IsLatinLetter(int codePoint)
    {
        return codePoint is >= 'A' and <= 'Z'
            or >= 'a' and <= 'z'
            or < 'A'
            or >= 0x00C0 and <= 0x02AF
            or >= 0x1E00 and <= 0x1EFF
            or >= 0x2C60 and <= 0x2C7F
            or >= 0xA720 and <= 0xA7FF;
    }

    private string RemoveAllPunctuationCharactersFrom(string name)
    {
        if (name is null)
            return "";

        var result = "";
        foreach (var character in name)
        {
            if (!char.IsPunctuation(character) && character != ' ' && character != '\t')
                result += character;
        }
        return result;
    }

    private AnalysisResult CalculateSpecialCharacterCount(string text, SpamfilterSettings settings)
    {
        var countPerCharacter = new Dictionary<char, int>();

        if (text != null)
            foreach (var character in text)
            {
                if (ThisCharacterIsSpecialCharacter(character, settings))
                    AddTheCountForThisCharacter(countPerCharacter, character);
            }

        var result = ConvertDictionaryToAnalysisResult(countPerCharacter);
        return result;
    }

    private AnalysisResult ConvertDictionaryToAnalysisResult(Dictionary<char, int> countPerCharacter)
    {
        var result = new AnalysisResult();
        result.Count = countPerCharacter.Values.Any() ? countPerCharacter.Values.Max() : 0;

        result.Details = "";
        foreach (var character in countPerCharacter.Keys)
            result.Details += $"{countPerCharacter[character]}x {character}, ";

        result.Details = result.Details.TrimEnd(',');
        return result;
    }

    private void AddTheCountForThisCharacter(Dictionary<char, int> countPerCharacter, char character)
    {
        if (countPerCharacter.ContainsKey(character))
            countPerCharacter[character] = countPerCharacter[character] + 1;
        else
            countPerCharacter.Add(character, 1);
    }

    private bool ThisCharacterIsSpecialCharacter(char character, SpamfilterSettings settings)
    {
        return !settings.SpecialCharacterWhitelist.Contains(character);
    }

    private int CalculateNonWhiteListCharacterCount(string text, SpamfilterSettings settings)
    {
        int count = 0;
        foreach(var character in text)
        {
            if (!settings.CharacterWhitelist.Contains(character) && character != ' ')
                count++;
        }
        return count;
    }
    #endregion



    #region ------------- Spamhaus Resolver -------------------------------------------------------
    private void InitResolver()
    {
        _debugLogger("Initializing Spamhaus resolver");

        _spamhausResolver = new SpamhausResolver()
            .UseQueryTimeout(TimeSpan.FromSeconds(Configuration.SpamQueryTimeoutInSeconds))
            .Initialize();
        
        _debugLogger("Initialized.");
    }

    private (bool,string) IpIsBlacklistedbySpamhaus(IPAddress ip)
    {
        if (_spamhausResolver is null)
            return (false, "");
        var result = _spamhausResolver.IsBlockedAsync(ip).GetAwaiter().GetResult();
        return (result != null, result ?? "");
    }
    #endregion
}
