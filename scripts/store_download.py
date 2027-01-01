"""Fetch the exact public retail MSIXBundle. No Partner Center credentials or licensing."""
import base64
from datetime import datetime, timedelta, timezone
import json
from urllib.parse import urlsplit
from urllib.request import Request
from uuid import uuid4
from xml.etree import ElementTree as ET
from xml.sax.saxutils import escape

from store_audit import http, product
from store_packages import version_parts
from store_plan import IDENTITY, require, sha

CATALOG = f"https://displaycatalog.mp.microsoft.com/v7.0/products/{product}?market=US&languages=en-US"
WU = "https://fe3.delivery.mp.microsoft.com/ClientWebService/client.asmx"
NS = "http://www.microsoft.com/SoftwareDistribution/Server/ClientWebService"
# Retail desktop targeting context for Windows Update, independent of the release version.
DEVICE = ("FlightRing=Retail;AttrDataVer=21;InstallLanguage=en-US;OSUILocale=en-US;"
          "InstallationType=Client;OSSkuId=48;App=WU;AppVer=10.0.26100.0;OSArchitecture=AMD64;"
          "IsFlightingEnabled=0;OSVersion=10.0.26100.0;DeviceFamily=Windows.Desktop;")


def catalog_item(doc, version):
    version_parts(version, candidate=True)
    full = f"{IDENTITY['Name']}_{version}_neutral_~_echhpq9pdbte8"
    packages = [p for sku in doc["Product"]["DisplaySkuAvailabilities"]
                for p in sku["Sku"]["Properties"].get("Packages", [])
                if p.get("PackageFullName") == full and p.get("PackageFormat") == "MsixBundle"
                and p["FulfillmentData"]["ProductId"] == product and p["HashAlgorithm"] == "SHA256"]
    # Multiple SKUs can point at the same package.
    matches = {(p["FulfillmentData"]["WuCategoryId"], p["Hash"], p["MaxDownloadSizeInBytes"]) for p in packages}
    require(len(matches) == 1, f"Expected one public Store package for {version}. Check rollout before retrying.")
    category, digest, size = matches.pop()
    require(len(base64.b64decode(digest, validate=True)) == 32 and 0 < size <= 512 * 1024**2, "Invalid catalog data")
    return full, category, digest, size


def query(action, body):
    endpoint = WU + ("/secured" if action == "GetExtendedUpdateInfo2" else "")
    now = datetime.now(timezone.utc)
    ticket = "<User/>" if action == "GetCookie" else "Retail"
    xml = f"""<s:Envelope xmlns:s="http://www.w3.org/2003/05/soap-envelope"
        xmlns:a="http://www.w3.org/2005/08/addressing"
        xmlns:u="http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-utility-1.0.xsd">
      <s:Header>
        <a:Action s:mustUnderstand="1">{NS}/{action}</a:Action>
        <a:MessageID>urn:uuid:{uuid4()}</a:MessageID>
        <a:To s:mustUnderstand="1">{endpoint}</a:To>
        <o:Security xmlns:o="http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd"
                    s:mustUnderstand="1">
          <u:Timestamp><u:Created>{now:%Y-%m-%dT%H:%M:%SZ}</u:Created>
            <u:Expires>{now + timedelta(minutes=10):%Y-%m-%dT%H:%M:%SZ}</u:Expires></u:Timestamp>
          <w:WindowsUpdateTicketsToken xmlns:w="http://schemas.microsoft.com/msus/2014/10/WindowsUpdateAuthorization"
               u:id="ClientMSA"><TicketType Name="MSA" Version="1.0" Policy="MBI_SSL">{ticket}</TicketType>
          </w:WindowsUpdateTicketsToken>
        </o:Security>
      </s:Header>
      <s:Body><{action} xmlns="{NS}">{body}</{action}></s:Body></s:Envelope>"""
    request = Request(endpoint, data=xml.encode(), headers={"Content-Type": "application/soap+xml; charset=utf-8"})
    with http.open(request, timeout=60) as response:
        return ET.fromstring(response.read())


def retail_updates(category):
    now = datetime.now(timezone.utc)
    cookie = query("GetCookie", f"""<oldCookie/><lastChange>2015-10-21T17:01:07Z</lastChange>
        <currentTime>{now:%Y-%m-%dT%H:%M:%SZ}</currentTime><protocolVersion>1.40</protocolVersion>""")
    expiry = escape(cookie.findtext(".//{*}Expiration"))
    data = escape(cookie.findtext(".//{*}EncryptedData"))
    # Windows Update non-leaf IDs for the desktop retail query, including
    # the AMD64 processor (11) and Store prerequisite (23110993).
    return query("SyncUpdates", f"""
        <cookie><Expiration>{expiry}</Expiration><EncryptedData>{data}</EncryptedData></cookie>
        <parameters><ExpressQuery>false</ExpressQuery>
        <InstalledNonLeafUpdateIDs><int>1</int><int>2</int><int>3</int><int>11</int>
        <int>23110993</int></InstalledNonLeafUpdateIDs>
        <OtherCachedUpdateIDs/><SkipSoftwareSync>false</SkipSoftwareSync>
        <NeedTwoGroupOutOfScopeUpdates>true</NeedTwoGroupOutOfScopeUpdates>
        <FilterAppCategoryIds><CategoryIdentifier><Id>{escape(category)}</Id></CategoryIdentifier></FilterAppCategoryIds>
        <TreatAppCategoryIdsAsInstalled>true</TreatAppCategoryIdsAsInstalled>
        <AlsoPerformRegularSync>false</AlsoPerformRegularSync><ComputerSpec/>
        <ExtendedUpdateInfoParameters><XmlUpdateFragmentTypes>
        <XmlUpdateFragmentType>Extended</XmlUpdateFragmentType></XmlUpdateFragmentTypes>
        <Locales><string>en-US</string><string>en</string></Locales></ExtendedUpdateInfoParameters>
        <ClientPreferredLanguages><string>en-US</string></ClientPreferredLanguages>
        <ProductsParameters><SyncCurrentVersionOnly>false</SyncCurrentVersionOnly>
        <DeviceAttributes>{DEVICE}</DeviceAttributes><CallerAttributes>Interactive=1;IsSeeker=0;</CallerAttributes>
        <Products/></ProductsParameters></parameters>""")


def resolve(updates, full, digest, size):
    fragments = {}
    for node in updates.iter():
        key, xml = node.findtext("{*}ID"), node.findtext("{*}Xml")
        if key and xml:
            fragments.setdefault(key, []).append(xml)
    matches = []
    for parts in fragments.values():
        if not any(full in part for part in parts):
            continue
        record = ET.fromstring("<Record>" + "".join(parts) + "</Record>")
        for file in record.iter("File"):
            if (file.get("InstallerSpecificIdentifier") == full and file.get("FileName", "").endswith(".msixbundle")
                    and file.findtext("AdditionalDigest") == digest and int(file.get("Size")) == size):
                matches.append((record.find("UpdateIdentity"), file.attrib["Digest"]))
    require(len(matches) == 1, "No unique Store update matches the catalog identity, size and SHA-256")
    identity, file_digest = matches[0]
    locations = query("GetExtendedUpdateInfo2", f"""
        <updateIDs><UpdateIdentity><UpdateID>{escape(identity.attrib['UpdateID'])}</UpdateID>
        <RevisionNumber>{int(identity.attrib['RevisionNumber'])}</RevisionNumber></UpdateIdentity></updateIDs>
        <infoTypes><XmlUpdateFragmentType>FileUrl</XmlUpdateFragmentType></infoTypes>
        <deviceAttributes>{DEVICE}</deviceAttributes>""")
    for item in locations.findall(".//{*}FileLocation"):
        if item.findtext("{*}FileDigest") == file_digest:
            url = item.findtext("{*}Url")
            dest = urlsplit(url)
            if (dest.scheme in ("http", "https") and not dest.username and dest.port is None
                    and (dest.hostname or "").endswith((".delivery.mp.microsoft.com", ".windowsupdate.com"))):
                return url
    raise ValueError("Missing Microsoft delivery URL")


def download(version, path):
    with http.open(CATALOG, timeout=45) as response:
        full, category, digest, size = catalog_item(json.load(response), version)
    url = resolve(retail_updates(category), full, digest, size)
    # Microsoft may issue HTTP content URLs. Pin bytes to BOTH HTTPS metadata
    # sources before parsing, then require Store signatures on all four containers.
    try:
        with http.open(url, timeout=180) as response:
            data = response.read(size + 1)
    except OSError:
        raise ValueError("Store CDN download failed. Retry the plan.") from None
    require(len(data) == size and sha(data) == base64.b64decode(digest).hex(), "Store CDN checksum mismatch")
    path.write_bytes(data)
