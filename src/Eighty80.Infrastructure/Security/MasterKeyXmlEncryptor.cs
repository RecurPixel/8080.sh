using System.Xml.Linq;
using Eighty80.Application.Abstractions;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.Extensions.DependencyInjection;

namespace Eighty80.Infrastructure.Security;

/// <summary>
/// Encrypts ASP.NET Core DataProtection key elements at rest using ISecretProtector
/// (AES-256-GCM + Row AAD) when an X.509 certificate is not configured.
/// </summary>
public sealed class MasterKeyXmlEncryptor(ISecretProtector secretProtector) : IXmlEncryptor
{
    internal const string TableName = "DataProtectionKeys";
    internal const string ColumnName = "xml_key";
    internal static readonly Guid KeyRingRowId = Guid.Parse("80800000-0000-7000-8000-000000000001");

    public EncryptedXmlInfo Encrypt(XElement plaintextElement)
    {
        ArgumentNullException.ThrowIfNull(plaintextElement);

        var rawXml = plaintextElement.ToString(SaveOptions.DisableFormatting);
        var protectedBytes = secretProtector.ProtectString(rawXml, TableName, KeyRingRowId, ColumnName);
        var encryptedElement = new XElement(
            "encryptedKey",
            new XAttribute("version", "1"),
            new XElement("value", Convert.ToBase64String(protectedBytes)));

        return new EncryptedXmlInfo(encryptedElement, typeof(MasterKeyXmlDecryptor));
    }
}

public sealed class MasterKeyXmlDecryptor(IServiceProvider services) : IXmlDecryptor
{
    public XElement Decrypt(XElement encryptedElement)
    {
        ArgumentNullException.ThrowIfNull(encryptedElement);

        var valueElement = encryptedElement.Element("value")
            ?? throw new InvalidOperationException("Encrypted DataProtection key element is missing <value>.");

        var protectedBytes = Convert.FromBase64String(valueElement.Value);
        var secretProtector = services.GetRequiredService<ISecretProtector>();
        var rawXml = secretProtector.UnprotectString(
            protectedBytes,
            MasterKeyXmlEncryptor.TableName,
            MasterKeyXmlEncryptor.KeyRingRowId,
            MasterKeyXmlEncryptor.ColumnName);

        return XElement.Parse(rawXml, LoadOptions.None);
    }
}
