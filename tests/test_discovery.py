"""Broadcast address of the Windows adapters (mgu7/discovery.py), with a simulated GetAdaptersAddresses."""
import ctypes
import struct
from pathlib import Path
import sys
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from mgu7 import discovery


class AdapterTests(unittest.TestCase):
    def test_octets_are_not_reversed_and_loopback_is_skipped(self):
        keep = []

        def get_adapters(family, flags, reserved, buf, size):
            pointer = ctypes.sizeof(ctypes.c_void_p)
            nxt = 0
            for ip, prefix in (((192, 168, 0, 43), 24), ((169, 254, 180, 104), 16), ((127, 0, 0, 1), 8)):
                sa = ctypes.create_string_buffer(struct.pack('<HH4B8x', 2, 0, *ip), 16)
                keep.append(sa)
                # Length, Flags, Next, Address (pointer, length), OnLinkPrefixLength, SiteIdPrefixLength
                raw = struct.pack('@LLPPi4xBB', 0, 0, nxt, ctypes.addressof(sa), 16, prefix, 0)
                node = ctypes.create_string_buffer(raw + b'\0' * pointer)
                keep.append(node)
                nxt = ctypes.addressof(node)
            struct.pack_into('@LLPPP', buf, 0, 0, 0, 0, 0, nxt)
            return 0

        class Dll:
            GetAdaptersAddresses = staticmethod(get_adapters)

        class Windll:
            iphlpapi = Dll

        with patch.object(discovery.platform, 'system', return_value='Windows'), \
                patch.object(ctypes, 'windll', Windll, create=True):
            self.assertEqual(sorted(discovery.windows_broadcast_addresses()), ['169.254.255.255', '192.168.0.255'])


if __name__ == '__main__':
    unittest.main()
