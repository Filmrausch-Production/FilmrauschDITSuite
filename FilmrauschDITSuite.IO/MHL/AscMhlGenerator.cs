using System;
using System.Collections.Generic;
using System.IO;
using System.Xml.Linq;
using FilmrauschDITSuite.Core.Models;

namespace FilmrauschDITSuite.IO.MHL
{
    public class AscMhlGenerator
    {
        public void GenerateReceipt(string destinationRoot, IEnumerable<MhlEntry> entries, string sourceName = "CameraDrive")
        {
            // 1. Ensure the ascmhl directory exists at the destination
            string mhlFolder = Path.Combine(destinationRoot, "ascmhl");
            if (!Directory.Exists(mhlFolder))
            {
                Directory.CreateDirectory(mhlFolder);
            }

            // Create a unique timestamped filename for the MHL receipt
            string timestamp = DateTime.UtcNow.ToString("yyyy-MM-ddTHH-mm-ssZ");
            string mhlFileName = $"Ingest_{timestamp}.mhl";
            string mhlPath = Path.Combine(mhlFolder, mhlFileName);

            // 2. Build the v2.0 MHL XML Structure
            XNamespace ns = "urn:ASC:MHL:v2.0";
            var root = new XElement(ns + "hashlist", new XAttribute("version", "2.0"));

            var creatorInfo = new XElement(ns + "creatorinfo",
                new XElement(ns + "name", "Filmrausch DIT Suite"),
                new XElement(ns + "version", "v6.0.0"),
                new XElement(ns + "creationdate", DateTime.UtcNow.ToString("O"))
            );
            root.Add(creatorInfo);

            // Append every file we successfully transferred and hashed
            foreach (var entry in entries)
            {
                var hashElement = new XElement(ns + "hash",
                    new XElement(ns + "file",
                        new XElement(ns + "path", entry.RelativePath),
                        new XElement(ns + "size", entry.Size.ToString()),
                        new XElement(ns + "lastmodified", entry.LastModifiedUtc)
                    ),
                    new XElement(ns + "hashformat", entry.HashAlgorithm),
                    new XElement(ns + "hashvalue", entry.HashString)
                );
                root.Add(hashElement);
            }

            // Save the .mhl file
            var doc = new XDocument(new XDeclaration("1.0", "utf-8", "yes"), root);
            doc.Save(mhlPath);

            // 3. Update the Directory Chain Tracking
            UpdateChain(mhlFolder, mhlFileName, sourceName);
        }

        private void UpdateChain(string mhlFolder, string newMhlFileName, string sourceName)
        {
            string chainPath = Path.Combine(mhlFolder, "ascmhl_chain.xml");
            XElement root;
            XNamespace ns = "urn:ASC:MHL:CHAIN:v2.0";

            // Load existing chain or create a new one
            if (File.Exists(chainPath))
            {
                root = XElement.Load(chainPath);
            }
            else
            {
                root = new XElement(ns + "chain", new XAttribute("version", "2.0"));
            }

            // Append the new link to the chain
            root.Add(new XElement(ns + "link",
                new XElement(ns + "mhlfile", newMhlFileName),
                new XElement(ns + "sourcename", sourceName),
                new XElement(ns + "date", DateTime.UtcNow.ToString("O"))
            ));

            var doc = new XDocument(new XDeclaration("1.0", "utf-8", "yes"), root);
            doc.Save(chainPath);
        }
    }
}