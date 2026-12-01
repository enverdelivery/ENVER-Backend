"""Offline contract fixtures: no host, process, credential source or network used."""
from copy import deepcopy
import json
from pathlib import Path
import runpy
import unittest

agent = runpy.run_path(str(Path(__file__).resolve().parents[1] / 'deploy' / 'host-evidence-agent.py'))
contract, closed = agent['runtime_contract'], agent['Closed']
old, new = agent['LEGACY_RUNTIME'], agent['PREQUAL_RUNTIME']


class RuntimeContract(unittest.TestCase):
    def setUp(self):
        self.old = dict(Media=dict(agent['MEDIA']), Jwt=dict(Key='SYNTHETIC_CANARY'))
        self.new = deepcopy(self.old)
        self.new['Media']['ExpectedBucketOwner'] = agent['OWNER']
        self.new['RescuerEnrollment'] = dict(agent['ENROLLMENT'])

    def test_projection_only(self):
        result = contract(json.dumps(self.new), new)
        self.assertEqual(result['runtimeContract'], new)
        self.assertIs(result['rescuerEnrollmentEnabled'], False)
        self.assertTrue(all(value is True for key, value in result.items() if key not in ('runtimeContract', 'rescuerEnrollmentEnabled')))
        for value in ('SYNTHETIC_CANARY', agent['OWNER'], agent['ENROLLMENT']['RulesVersion'], agent['ENROLLMENT']['PolicyVersion']):
            self.assertNotIn(value, json.dumps(result))

    def test_old_is_not_new(self):
        self.assertEqual(contract(json.dumps(self.old), old)['runtimeContract'], old)
        for payload, expected in [(self.old, new), (self.new, old), (self.new, 'unknown')]:
            with self.subTest(expected=expected), self.assertRaises(closed):
                contract(json.dumps(payload), expected)

    def test_invalid_prequal_fails_closed(self):
        for section, key, value in [('Media', 'ExpectedBucketOwner', int(agent['OWNER'])),
                                    ('Media', 'ExpectedBucketOwner', '0'*12), ('Media', 'MaxReservationsPerWindow', '10'),
                                    ('RescuerEnrollment', 'Enabled', True), ('RescuerEnrollment', 'Enabled', 0),
                                    ('RescuerEnrollment', 'PolicyVersion', 'different'), ('RescuerEnrollment', 'WindowMinutes', 11)]:
            payload = deepcopy(self.new)
            payload[section][key] = value
            with self.subTest(section=section, key=key), self.assertRaises(closed):
                contract(json.dumps(payload), new)
        for key in self.new['RescuerEnrollment']:
            payload = deepcopy(self.new)
            del payload['RescuerEnrollment'][key]
            with self.subTest(missing=key), self.assertRaises(closed):
                contract(json.dumps(payload), new)


if __name__ == '__main__':
    unittest.main()
