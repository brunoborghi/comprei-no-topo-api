import json
import os
from functools import lru_cache
from google.cloud import storage
from google.api_core.exceptions import NotFound

@lru_cache
def client():
    return storage.Client()

def blob(name):
    return storage.Blob.from_string(os.environ['BDI_ROOT'] + '/' + name + '.json', client=client())

def read(name, default=None):
    try:
        return json.loads(blob(name).download_as_bytes())
    except NotFound:
        if default is None:
            raise
        return default

def write(name, data):
    blob(name).upload_from_string(json.dumps(data, sort_keys=True),content_type='application/json')
