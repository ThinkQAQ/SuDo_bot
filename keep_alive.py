from flask import Flask
from multiprocessing import Process
import os

app = Flask('')
server = None


@app.route('/')
def main():
    return 'Bot is alive!'


def run():
    app.run(host="0.0.0.0", port=int(os.environ.get("PORT", "8080")))


def keep_alive():
    global server
    server = Process(target=run, daemon=True)
    server.start()


def shutdown():
    global server
    server.terminate()
