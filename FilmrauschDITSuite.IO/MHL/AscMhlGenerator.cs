using System;
using System.Collections.Generic;
using System.IO;
using System.Xml;
using System.Xml.Linq;
using FilmrauschDITSuite.Core.Models;

namespace FilmrauschDITSuite.IO.MHL
{
    public class AscMhlGenerator
    {
        private static readonly XmlReaderSettings SafeXmlReaderSettings = new()
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersFromEntities = 1024
        };

        public string GenerateReceipt(string destinationRoot, IEnumerable<MhlEntry> entries, string sourceName = "CameraDrive")
        {
            string mhlFolder = Path.Combine(destinationRoot, "ascmhl");
            if (!Directory.Exists(mhlFolder))
            {
                Directory.CreateDirectory(mhlFolder);
            }

            // Include milliseconds + collision check so rapid back-to-back syncs never overwrite each other
            string timestamp = DateTime.UtcNow.ToString("yyyy-MM-ddTHH-mm-ss-fffZ");
            string mhlFileName = $"Ingest_{timestamp}.mhl";
            string mhlPath = Path.Combine(mhlFolder, mhlFileName);
            int disambig = 1;
            while (File.Exists(mhlPath))
            {
                mhlFileName = $"Ingest_{timestamp}_{disambig++}.mhl";
                mhlPath = Path.Combine(mhlFolder, mhlFileName);
            }

            XNamespace ns = "urn:ASC:MHL:v2.0";
            var root = new XElement(ns + "hashlist", new XAttribute("version", "2.0"));

            string appVer = typeof(AscMhlGenerator).Assembly.GetName().Version?.ToString(3) ?? "1.1.0";
            var creatorInfo = new XElement(ns + "creatorinfo",
                new XElement(ns + "name", "Filmrausch DIT Suite"),
                new XElement(ns + "version", $"v{appVer}"),
                new XElement(ns + "creationdate", DateTime.UtcNow.ToString("O"))
            );
            root.Add(creatorInfo);

            foreach (var entry in entries)
            {
                string normalizedRel = (entry.RelativePath ?? string.Empty).Replace('\\', '/');
                var hashElement = new XElement(ns + "hash",
                    new XElement(ns + "file",
                        new XElement(ns + "path", normalizedRel),
                        new XElement(ns + "size", entry.Size.ToString()),
                        new XElement(ns + "lastmodified", entry.LastModifiedUtc)
                    ),
                    new XElement(ns + "hashformat", entry.HashAlgorithm),
                    new XElement(ns + "hashvalue", entry.HashString)
                );
                root.Add(hashElement);
            }

            var doc = new XDocument(new XDeclaration("1.0", "utf-8", "yes"), root);
            string tempMhlPath = $"{mhlPath}.{Guid.NewGuid():N}.tmp";
            doc.Save(tempMhlPath);
            File.Move(tempMhlPath, mhlPath, overwrite: true);

            UpdateChain(mhlFolder, mhlFileName, sourceName);
            return mhlPath;
        }

        private void UpdateChain(string mhlFolder, string newMhlFileName, string sourceName)
        {
            string chainPath = Path.Combine(mhlFolder, "ascmhl_chain.xml");
            XElement root;
            XNamespace ns = "urn:ASC:MHL:CHAIN:v2.0";

            if (File.Exists(chainPath))
            {
                try
                {
                    using var reader = XmlReader.Create(chainPath, SafeXmlReaderSettings);
                    root = XElement.Load(reader);
                }
                catch (XmlException)
                {
                    // Never lose a fresh MHL receipt due to a corrupted chain XML on an external drive
                    string corruptBackup = Path.Combine(mhlFolder, $"ascmhl_chain.corrupt-{DateTime.UtcNow:yyyyMMddHHmmss}.xml");
                    try { File.Move(chainPath, corruptBackup, overwrite: true); } catch { }
                    root = new XElement(ns + "chain", new XAttribute("version", "2.0"));
                }
            }
            else
            {
                root = new XElement(ns + "chain", new XAttribute("version", "2.0"));
            }

            root.Add(new XElement(ns + "link",
                new XElement(ns + "mhlfile", newMhlFileName),
                new XElement(ns + "sourcename", sourceName),
                new XElement(ns + "date", DateTime.UtcNow.ToString("O"))
            ));

            string tempChainPath = $"{chainPath}.{Guid.NewGuid():N}.tmp";
            var doc = new XDocument(new XDeclaration("1.0", "utf-8", "yes"), root);
            doc.Save(tempChainPath);
            File.Move(tempChainPath, chainPath, overwrite: true);
        }
    }
}
