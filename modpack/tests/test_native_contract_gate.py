import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
import compat_check


class RequiredNativeMembers(unittest.TestCase):
    def test_missing_required_member_is_rejected_even_before_baseline_exists(self):
        validate = getattr(compat_check, "check_required_members", lambda api, pairs: [])
        errors = validate({}, [("Native.Converter", "ConvertToWorker")])
        self.assertEqual(errors, ["required native member missing: Native.Converter::ConvertToWorker"])

    def test_existing_member_is_accepted(self):
        api = {"Native.Converter": {"base": "", "methods": {"ConvertToWorker": []},
                                    "fields": {}, "props": {}}}
        validate = getattr(compat_check, "check_required_members", lambda api, pairs: [])
        self.assertEqual(validate(api, [("Native.Converter", "ConvertToWorker")]), [])


if __name__ == "__main__":
    unittest.main()
