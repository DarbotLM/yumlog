"""Runs with the system interpreter that owns the distribution's AT-SPI binding."""
import sys

import pyatspi


def window_text(pid, title):
    matches = [window for app in pyatspi.Registry.getDesktop(0)
               if app and app.get_process_id() == pid for window in app
               if window and window.name == title]
    if len(matches) != 1:
        return ""
    pending = matches
    lines, seen = [], set()
    size = 0
    for _ in range(1000):
        if not pending or size >= 40000:
            break
        node = pending.pop()
        if node.getRole() == pyatspi.ROLE_PASSWORD_TEXT:
            continue
        values = [node.name]
        try:
            text = node.queryText()
            values.append(text.getText(0, min(text.characterCount, 40000 - size)))
        except NotImplementedError:
            pass
        for value in values:
            if value and value not in seen and size < 40000:
                seen.add(value)
                lines.append(value[:40000 - size])
                size += len(lines[-1]) + 1
        for index in reversed(range(min(node.childCount, 1000 - len(pending)))):
            child = node[index]
            if child:
                pending.append(child)
    return "\n".join(lines)


if __name__ == "__main__":
    sys.stdout.buffer.write(window_text(int(sys.argv[1]), sys.argv[2]).encode("utf-8"))
