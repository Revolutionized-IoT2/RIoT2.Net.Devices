using System.Net.Mail;

namespace RIoT2.Net.Devices.Models
{
    public class MailMsg
    {
        public string Body { get; set; }
        public string To { get; set; }
        public string Subject { get; set; }

        /// <summary>File names in the node's documents folder (Data/documents), such as a report a device wrote.</summary>
        public List<string>? Attachments { get; set; }

        public MailMessage GetMailMessage(string from)
        {
            return new MailMessage(from, To, Subject, Body);
        }
    }
}
