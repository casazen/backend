using Casazen.Core.Suppliers;
using System.Net.Mail;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Casazen.Web.StaffCrm;

public sealed record Prospect(
    string Id, string Name, string Country, string Area,
    string Email = "", string Phone = "", string Whatsapp = "", string Source = "",
    string Segment = "", string Priority = "", string Role = "", string Approach = "",
    string Script = "", string Draft = "", string Subject = "", string Language = "",
    string Notes = "", string Stage = "Da qualificare", string Next = "",
    string EmailProof = "", string WhatsappProof = "", string CallProof = "",
    bool Blocked = false, int Revision = 0, string Contact = "", bool Supplier = false, string ComuneCode = "")
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static readonly string[] Stages = ["Da qualificare", "Qualificata", "Contattata", "Demo fissata", "Cliente", "Non pertinente"];

    public bool Valid() =>
        (!Supplier || ((Segment == "" || ServiceCategories.IsKnown(Segment)) &&
            (ComuneCode == "" || (Country == "IT" && Regex.IsMatch(ComuneCode, @"^[0-9]{6}\z"))))) &&
        !string.IsNullOrWhiteSpace(Name) && Name.Length <= 150 && !Name.Any(char.IsControl) &&
        Regex.IsMatch(Id, "^[a-zA-Z0-9-]{1,60}\\z") && Country is "IT" or "CH" &&
        Area.Length <= 150 && !Area.Any(char.IsControl) && Contact.Length <= 120 && !Contact.Any(char.IsControl) &&
        (Email == "" || (Email.Length <= 254 && MailAddress.TryCreate(Email, out var address) && address.Address == Email && !Email.Any(char.IsControl))) &&
        ValidNumber(Phone) && ValidNumber(Whatsapp) && (Stages.Contains(Stage) || (Supplier && Stage is "Interessata" or "Partner")) &&
        (Next == "" || DateOnly.TryParseExact(Next, "yyyy-MM-dd", out _)) &&
        JsonSerializer.Serialize(this, Json).Length <= 24000;

    private static bool ValidNumber(string value) =>
        value == "" || Regex.IsMatch(value, @"^\+[1-9][0-9]{6,14}\z");

    public string Address(string channel) => channel == "whatsapp" ? Whatsapp : Email;

    public bool Eligible(string channel) =>
        !Blocked && Stage != "Non pertinente" && channel switch
        {
            "invite" => Supplier && Country == "IT" && ComuneCode.Length == 6 && ServiceCategories.IsKnown(Segment)
                && Email.Length > 0 && !string.IsNullOrWhiteSpace(EmailProof),
            "email" => Email.Length > 0 && !string.IsNullOrWhiteSpace(EmailProof),
            "whatsapp" => Whatsapp.Length > 0 && !string.IsNullOrWhiteSpace(WhatsappProof),
            "call" => Phone.Length > 0 && !string.IsNullOrWhiteSpace(CallProof),
            _ => false
        };

    public string Render(string template) => Regex.Replace(template, @"\{(azienda|zona|referente)\}", match =>
        match.Value switch { "{azienda}" => Name, "{zona}" => Area, _ => Contact });

    // An edited destination never inherits the previous recipient's permission.
    public Prospect ForUpdate(Prospect previous) => this with
    {
        Revision = previous.Revision + 1,
        EmailProof = Blocked || previous.Email != Email ? "" : EmailProof,
        WhatsappProof = Blocked || previous.Whatsapp != Whatsapp ? "" : WhatsappProof,
        CallProof = Blocked || previous.Phone != Phone ? "" : CallProof
    };
}

public sealed record Campaign(Guid Batch, string Channel, string Subject, string Body, Dictionary<string, int> Recipients);
public sealed record Delivery(string To, string Subject, string Body, string Template, string Language, string Company, string Area, int Revision);
