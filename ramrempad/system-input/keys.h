#pragma once
#include "protocol.h"

namespace rrp {
inline bool shiftKey(WPARAM vk) { return vk == VK_SHIFT || vk == VK_LSHIFT || vk == VK_RSHIFT; }
inline bool modifierKey(WPARAM vk) {
    return shiftKey(vk) || vk == VK_CONTROL || vk == VK_LCONTROL || vk == VK_RCONTROL ||
           vk == VK_MENU || vk == VK_LMENU || vk == VK_RMENU || vk == VK_LWIN || vk == VK_RWIN;
}

// US punctuation positions belong to the Chinese keyboard profile. Avoid
// ToUnicodeEx here because it can consume a dead key from the application.
inline bool translate(WPARAM vk, bool shift, bool control, bool alt, bool caps,
                      bool composing, bool english, Packet& packet) {
    if (alt) return false;
    if (vk == VK_CAPITAL && composing) { packet.command = Command::Finish; return true; }
    if (caps || english) return false;
    packet.modifiers = (shift ? 1u : 0u) | (control ? 4u : 0u);
    if (control) {
        if (vk == VK_DELETE && composing) packet.key = 0xffff;
        else if (vk == VK_OEM_PERIOD && !shift) packet.key = '.';
        else if (shift && vk >= '0' && vk <= '9') packet.key = (DWORD)vk;
        return packet.key != 0;
    }
    if (vk >= 'A' && vk <= 'Z') packet.key = (DWORD)vk + (shift ? 0 : 32);
    else if (vk >= '0' && vk <= '9') {
        // Decline idle digits in OnTestKeyDown too. Some hosts do not replay
        // a key claimed there even if OnKeyDown later declines it.
        if (!composing && !shift) return false;
        packet.key = shift ? ")!@#$%^&*("[vk-'0'] : (DWORD)vk;
    }
    else switch (vk) {
    case VK_OEM_1: packet.key = shift ? ':' : ';'; break;
    case VK_OEM_PLUS: packet.key = shift ? '+' : '='; break;
    case VK_OEM_COMMA: packet.key = shift ? '<' : ','; break;
    case VK_OEM_MINUS: packet.key = shift ? '_' : '-'; break;
    case VK_OEM_PERIOD: packet.key = shift ? '>' : '.'; break;
    case VK_OEM_2: packet.key = shift ? '?' : '/'; break;
    case VK_OEM_3: packet.key = shift ? '~' : 96; break;
    case VK_OEM_4: packet.key = shift ? '{' : '['; break;
    case VK_OEM_5: packet.key = shift ? '|' : '\\'; break;
    case VK_OEM_6: packet.key = shift ? '}' : ']'; break;
    case VK_OEM_7: packet.key = shift ? '"' : '\''; break;
    default:
        if (!composing) return false;
        switch (vk) {
        case VK_SPACE: packet.key = ' '; break;
        case VK_BACK: packet.key = 0xff08; break;
        case VK_TAB: packet.key = 0xff09; break;
        case VK_RETURN: packet.key = 0xff0d; break;
        case VK_ESCAPE: packet.key = 0xff1b; break;
        case VK_HOME: packet.key = 0xff50; break;
        case VK_LEFT: packet.key = 0xff51; break;
        case VK_UP: packet.key = 0xff52; break;
        case VK_RIGHT: packet.key = 0xff53; break;
        case VK_DOWN: packet.key = 0xff54; break;
        case VK_PRIOR: packet.key = 0xff55; break;
        case VK_NEXT: packet.key = 0xff56; break;
        case VK_END: packet.key = 0xff57; break;
        case VK_DELETE: packet.key = 0xffff; break;
        default: return false;
        }
    }
    return true;
}
}
