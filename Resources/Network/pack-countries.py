# Makes countries.bin, the table Pulse finds a country in, from DB-IP's free list of which
# addresses belong to which country (CC BY 4.0, https://db-ip.com/db/download/ip-to-country-lite).
#
#     python pack-countries.py dbip-country-lite-2026-12.csv.gz countries.bin
#
# The result is committed rather than fetched when building, as DB-IP publishes a new list every
# month in place of the last. The layout is read by Models/Network/Countries.cs:
#
#     "PULSECC1"                      the format
#     6 bytes, 2 bytes                the month of the list, "202612", and nothing
#     3 x uint32                      how many countries, IPv4 ranges and IPv6 ranges
#     2 bytes each                    the countries' codes; "ZZ" is nobody's
#     (to a multiple of 8)
#     uint64 each                     where each IPv6 range starts, its first 64 bits
#     uint32 each                     where each IPv4 range starts
#     1 byte each, IPv6 then IPv4     each range's country, its place among the codes
#
# A range ends where the next one starts. Everything is little-endian and in order, so an address
# is found by halving, straight in the file.
import csv, gzip, ipaddress, io, re, struct, sys
from array import array

source, target = sys.argv[1:3]
month = "".join(re.search(r"(\d{4})-(\d{2})", source).groups())
rows = list(csv.reader(io.StringIO(gzip.open(source, "rb").read().decode("utf-8"))))
codes = sorted({code for _, _, code in rows})
assert len(codes) < 256 and all(re.fullmatch("[A-Z]{2}", c) for c in codes)
number = {code: i for i, code in enumerate(codes)}

def ranges(version, shift):
    starts, countries, expected = [], bytearray(), 0
    for first, last, code in rows:
        first, last = ipaddress.ip_address(first), ipaddress.ip_address(last)
        if first.version != version: continue
        assert int(first) == expected, f"the list skips something before {first}"
        expected = int(last) + 1
        start = int(first) >> shift
        # A network smaller than 64 bits' worth shares its start with its neighbour; the first stays.
        if starts and start == starts[-1]: continue
        if countries and countries[-1] == number[code]: continue
        starts.append(start); countries.append(number[code])
    assert expected == 1 << (32 if version == 4 else 128), "the list ends early"
    return starts, bytes(countries)

v4, c4 = ranges(4, 0)
v6, c6 = ranges(6, 64)
head = b"PULSECC1" + month.encode() + b"\0\0" + struct.pack("<III", len(codes), len(v4), len(v6)) + "".join(codes).encode()
head += b"\0" * (-len(head) % 8)
assert sys.byteorder == "little"
data = head + array("Q", v6).tobytes() + array("I", v4).tobytes() + c6 + c4
open(target, "wb").write(data)
print(f"{len(codes)} countries, {len(v4)} IPv4 and {len(v6)} IPv6 ranges, {len(data) / 1e6:.1f} MB")
