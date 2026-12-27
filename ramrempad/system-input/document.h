#pragma once
#include "client.h"
#include "field.h"

namespace rrp {
// This span belongs to the input method. It contains only positions, not a
// copy of the application's text. Do not call GetText, even to verify a delete.
class DocumentSpan {
    Ptr<ITfRange> owned;
    LONG start = -1, length = 0, fieldEnd = -1;
    DWORD receipt = 0;
    uint64_t context = 0, window = 0;
    ULONGLONG deleteUntil = 0, echoUntil = 0;
    WPARAM deletionKey = 0;
    LONG pendingUnits = 0;
    bool wordDelete = false;
    DocumentPosition last{}, caret{}, insertion{}, beforeDelete{};
    bool cached = false;

    static bool extent(ITfRange* range, LONG& at, LONG& count) {
        Ptr<ITfRangeACP> acp;
        return acp.query(range) && acp->GetExtent(&at, &count) == S_OK && at >= 0 && count >= 0;
    }
    // ACP measures UTF-16 offsets, including the end position. No field text
    // or selection contents are needed to check the change in length.
    static LONG endPosition(ITfContext* ctx,TfEditCookie cookie) {
        Ptr<ITfRange> end;
        LONG at, count;
        return ctx->GetEnd(cookie,end.put()) == S_OK && end && extent(end.get(),at,count) && !count ? at : -1;
    }
    bool align(LONG count) {
        LONG at, n;
        if (extent(owned.get(), at, n) && at == start && n == count) return true;
        // This is a private cloned range. Neither the app caret nor its
        // selection is moved when the store echoes a change already applied.
        Ptr<ITfRangeACP> acp;
        return acp.query(owned.get()) && acp->SetExtent(start,count) == S_OK &&
            extent(owned.get(),at,n) && at == start && n == count;
    }
    bool covers(ITfRange* selection, DocumentPosition& value) const {
        LONG at, count;
        if (!extent(selection, at, count) || at < start || at - start > length ||
            count > length - (at - start)) return false;
        value = {at - start, count};
        return true;
    }
    bool confirmDelete(Client& pipe, LONG offset, LONG removed, LONG end) {
        if (!deleteUntil || GetTickCount64() > deleteUntil || offset < 0 || removed <= 0 ||
            removed > length || offset > length - removed || (fieldEnd >= 0 && end >= 0 && fieldEnd - end != removed))
            return false;
        if (beforeDelete.length) {
            if (offset != beforeDelete.offset || removed != beforeDelete.length) return false;
        } else {
            if ((deletionKey == VK_BACK ? offset + removed : offset) != beforeDelete.offset) return false;
            // A whole-field clear following one unhandled key is not proof
            // of a multi-character deletion.
            if (!wordDelete && removed > pendingUnits) return false;
        }
        if (!align(length - removed) ||
            !pipe.receipt(Command::Deleted, receipt, window, context, {offset, removed})) return false;
        length -= removed;
        caret = {offset,0};
        fieldEnd = end;
        cached = false;
        echoUntil = 0;
        pendingUnits -= removed;
        if (!length) clear();
        else if (beforeDelete.length || wordDelete || pendingUnits <= 0) deleteUntil = 0;
        else beforeDelete = caret;
        return true;
    }

    // A host may only notify selection changes. Reconcile a pending key from
    // both absolute positions before a new composition can request context.
    void reconcile(Client& pipe, ITfContext* ctx, TfEditCookie cookie, ITfRange* selection) {
        if (start < 0 || fieldEnd < 0 || !deleteUntil) return;
        LONG end = endPosition(ctx, cookie);
        if (end < 0 || end == fieldEnd) return;
        LONG pos, count;
        if (!extent(selection,pos,count) || count || pos < start ||
            !confirmDelete(pipe,pos-start,fieldEnd-end,end)) clear();
    }

public:
    bool active() const { return owned.get() != nullptr; }
    void clear() {
        cached = false;
        owned.reset();
        length = 0;
        start = fieldEnd = -1;
        deleteUntil = echoUntil = 0;
        caret = {};
        receipt = 0;
    }
    // Backspace and Delete are still handled by the app. They only arm a
    // check for an actual contraction of the span, never a speculative edit.
    void key(WPARAM vk, bool composing, bool control) {
        if (!owned || composing) return;
        if (vk == VK_RETURN || vk == VK_TAB) { clear(); return; }
        // A renderer may acknowledge an edit after key-up. A key alone is
        // never authority to delete, particularly Delete at the end of a run.
        if (vk == VK_BACK || vk == VK_DELETE) {
            ULONGLONG now = GetTickCount64();
            bool consecutive = now <= deleteUntil && vk == deletionKey && !control && !wordDelete &&
                !caret.length && caret.offset == beforeDelete.offset;
            deleteUntil = 0;
            if (caret.offset < 0 || (!caret.length &&
                (vk == VK_BACK ? !caret.offset : caret.offset == length))) return;
            pendingUnits = consecutive && pendingUnits < length ? pendingUnits + 1 : 1;
            wordDelete = control;
            beforeDelete = caret;
            deletionKey = vk;
            deleteUntil = now + 1200;
        } else {
            if (control || vk < 'A' || vk > 'Z') deleteUntil = 0;
            echoUntil = 0;
        }
    }
    // The existing preedit selection check already compares both ends.
    // Reuse only inside that same preedit, with a working edit sink.
    // Recheck for commits, deletion, new compositions and any host change.
    DocumentPosition* position(Client& pipe, ITfContext* ctx, TfEditCookie cookie, ITfRange* selection, bool unchanged) {
        if (!cached || !unchanged) {
            reconcile(pipe,ctx,cookie,selection);
            deleteUntil = 0;
            last = caret = locatePosition(cookie, selection);
            cached = active() && last.offset >= 0;
        }
        return &last;
    }
private:
    DocumentPosition locatePosition(TfEditCookie cookie, ITfRange* selection) {
        DocumentPosition result;
        if (!owned) return result;
        if (start < 0) {
            // Some TSF implementations only support relative range comparisons.
            BOOL atEnd = FALSE, empty = FALSE;
            if (selection->IsEmpty(cookie, &empty) == S_OK && empty &&
                selection->IsEqualStart(cookie, owned.get(), TF_ANCHOR_END, &atEnd) == S_OK && atEnd)
                return {length, 0};
        } else {
            LONG at, count;
            if (extent(owned.get(), at, count) && at == start && count == length &&
                covers(selection, result)) return result;
        }
        clear();
        return {};
    }

public:
    void inserted(Client& pipe, ITfContext* ctx, TfEditCookie cookie, ITfRange* range, const Packet& packet,
                  const Response& response, DocumentPosition where) {
        cached = false;
        if (!pipe.receipt(Command::Applied, response.sequence, packet.window, packet.context) || !range) {
            clear();
            return;
        }
        LONG at, count;
        bool absolute = extent(range, at, count);
        LONG n = (LONG)response.length;
        if (absolute && count != n) { clear(); return; }
        LONG before = 0, after = 0;
        if (where.offset >= 0 && owned && length + n - where.length <= 8192) {
            before = where.offset;
            after = length - before - where.length;
            if (absolute && (start < 0 || at - start != before)) { clear(); return; }
        }
        Ptr<ITfRange> next;
        if (range->Clone(next.put()) != S_OK || !next ||
            (before && FAILED(next->ShiftStartToRange(cookie, owned.get(), TF_ANCHOR_START))) ||
            (after && FAILED(next->ShiftEndToRange(cookie, owned.get(), TF_ANCHOR_END)))) {
            clear();
            return;
        }
        owned.reset(next.get());
        start = absolute ? at - before : -1;
        length = before + n + after;
        fieldEnd = absolute ? endPosition(ctx, cookie) : -1;
        insertion = {before,n};
        caret = {before+n,0};
        echoUntil = GetTickCount64() + 600;
        receipt = response.sequence;
        context = packet.context;
        window = packet.window;
        deleteUntil = 0;
    }

    void changed(Client& pipe, ITfContext* ctx, TfEditCookie cookie, ITfEditRecord* record) {
        if (!owned) return;
        cached = false;
        if (!pipe.linked()) { clear(); return; }
        Ptr<IEnumTfRanges> updates;
        if (record->GetTextAndPropertyUpdates(TF_GTP_INCL_TEXT, nullptr, 0, updates.put()) != S_OK ||
            !updates) return;
        Ptr<ITfRange> affected, current;
        ULONG got = 0;
        bool edited = updates->Next(1, affected.put(), &got) == S_OK && got == 1 && affected;
        BOOL moved = FALSE;
        if (!edited && (record->GetSelectionStatus(&moved) != S_OK || !moved)) return;
        if (start < 0) { if (edited) clear(); return; }
        TF_SELECTION selection{};
        HRESULT hr = ctx->GetSelection(cookie, TF_DEFAULT_SELECTION, 1, &selection, &got);
        *current.put() = selection.range;
        DocumentPosition position;
        if (hr != S_OK || got != 1 || !current || selection.style.fInterimChar ||
            !linkedField(fieldAccess(ctx, cookie, current.get()))) { clear(); return; }
        if (!edited) {
            reconcile(pipe,ctx,cookie,current.get());
            if (!owned) return;
            if (!covers(current.get(),position)) position = {};
            if (position.offset != caret.offset || position.length != caret.length) echoUntil = deleteUntil = 0;
            caret = position;
            return;
        }
        Ptr<ITfRange> extra;
        LONG changeAt, inserted, pos, count;
        if (updates->Next(1, extra.put(), &got) != S_FALSE ||
            !extent(affected.get(), changeAt, inserted) || changeAt < start ||
            !extent(current.get(), pos, count) || count) { clear(); return; }
        LONG end = endPosition(ctx, cookie);
        LONG offset = changeAt - start;
        if (inserted) {
            // Some stores report our insertion a second time after the edit
            // session. Accept only that precise range with unchanged size and caret.
            if (GetTickCount64() > echoUntil || fieldEnd < 0 || fieldEnd != end ||
                offset != insertion.offset || inserted != insertion.length ||
                pos != changeAt + inserted || !align(length)) clear();
            echoUntil = 0;
            return;
        }
        LONG at, remaining;
        if (pos != changeAt || !extent(owned.get(), at, remaining) || at != start ||
            remaining >= length || !confirmDelete(pipe,offset,length-remaining,end)) clear();
    }
};
}
