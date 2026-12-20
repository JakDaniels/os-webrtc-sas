// os-webrtc-sas: WebRTC voice for OpenSimulator using SpatialAudioServer.
// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
//
// SAS jukebox: plays the files listed in the "Playlist" notecard, one after another, into the voice room this object
// stands in. The sound comes from the object and follows it when it is moved. The owner touches it for a menu.
//
// The notecard: one file per line, as the SpatialAudioServer knows it (a file in its media folder), e.g.
//   file:song-one.ogg
//   file:song-two.flac
// Lines that are empty or start with # are skipped.
//
// Needs the os-webrtc-sas module with SpatialAudioServer 0.10.0 or later, a voice room on the acoustic engine (others
// do not play sources), and [OSSL] AllowMODFunctions = true. The object's owner must be allowed to set the room's sound:
// the parcel owner (or an estate owner/manager) for a parcel's own room, an estate owner/manager for the region's.
// Deleting or taking the object removes its sound.

string PLAYLIST = "Playlist";
string SOURCE = "jukebox"; // the source's name: unique in the voice room
float WIDTH = 2.0;         // stereo: metres between the left and right channels, either side of the object
                           // (left on the object's local +Y side, right on -Y), turning and moving with it

list tracks;
integer track;
integer playing;
float volume = 1.0;
integer stereo = TRUE; // FALSE: mixed down to mono, heard from the object itself
key reading;
integer line;
integer channel;
integer listener;

say(string error)
{
    if (error != "")
    {
        llOwnerSay("Jukebox: " + error);
    }
}

play(integer n)
{
    integer count = llGetListLength(tracks);
    if (count == 0)
    {
        llOwnerSay("Jukebox: no files in the '" + PLAYLIST + "' notecard");
        return;
    }
    track = (n + count) % count;
    string error = sasSetSource(SOURCE, ["url", llList2String(tracks, track), "volume", volume, "loop", FALSE,
        "playing", TRUE, "restart", TRUE, "stereo", WIDTH * stereo]);
    playing = error == "";
    say(error);
    if (playing)
    {
        llSetText(llList2String(tracks, track), <1, 1, 1>, 1);
    }
}

// The value after a name in sasGetSource's list, "" if it is not there.
string value(list source, string name)
{
    integer i = llListFindList(source, [name]);
    if (i < 0)
    {
        return "";
    }
    return llList2String(source, i + 1);
}

menu(key who)
{
    llListenRemove(listener);
    channel = -1 - (integer)llFrand(1000000000);
    listener = llListen(channel, "", who, "");
    string pause = "Pause";
    if (!playing)
    {
        pause = "Play";
    }
    string width = "Stereo";
    if (stereo)
    {
        width = "Mono";
    }
    llDialog(who, "Jukebox: " + llList2String(tracks, track) + "\nVolume " + (string)llRound(volume * 100) + "%",
        ["Softer", "Louder", width, "Previous", pause, "Next", "Stop"], channel);
}

default
{
    state_entry()
    {
        tracks = [];
        line = 0;
        if (llGetInventoryType(PLAYLIST) != INVENTORY_NOTECARD)
        {
            llOwnerSay("Jukebox: no '" + PLAYLIST + "' notecard yet");
            return;
        }
        reading = llGetNotecardLine(PLAYLIST, line);
    }

    on_rez(integer start)
    {
        llResetScript();
    }

    changed(integer change)
    {
        if (change & CHANGED_INVENTORY)
        {
            llResetScript();
        }
    }

    dataserver(key query, string data)
    {
        if (query != reading)
        {
            return;
        }
        if (data == EOF)
        {
            llOwnerSay("Jukebox: " + (string)llGetListLength(tracks) + " files. Touch for the menu.");
            // Every 2 s: on to the next file when one ends (the server says how each source is doing).
            llSetTimerEvent(2);
            play(0);
            return;
        }
        data = llStringTrim(data, STRING_TRIM);
        if (data != "" && llGetSubString(data, 0, 0) != "#")
        {
            tracks += data;
        }
        reading = llGetNotecardLine(PLAYLIST, ++line);
    }

    touch_start(integer n)
    {
        if (llDetectedKey(0) == llGetOwner())
        {
            menu(llDetectedKey(0));
        }
    }

    listen(integer ch, string name, key id, string answer)
    {
        llListenRemove(listener);
        if (answer == "Next")
        {
            play(track + 1);
        }
        else if (answer == "Previous")
        {
            play(track - 1);
        }
        else if (answer == "Pause")
        {
            say(sasPauseSource(SOURCE));
            playing = FALSE;
        }
        else if (answer == "Play")
        {
            if (llGetListLength(sasGetSource(SOURCE)) == 0)
            {
                play(track);
            }
            else
            {
                say(sasPlaySource(SOURCE));
                playing = TRUE;
            }
        }
        else if (answer == "Louder" || answer == "Softer")
        {
            if (answer == "Louder")
            {
                volume = llListStatistics(LIST_STAT_MIN, [volume + 0.25, 4.0]);
            }
            else
            {
                volume = llListStatistics(LIST_STAT_MAX, [volume - 0.25, 0.0]);
            }
            say(sasSetSource(SOURCE, ["volume", volume]));
        }
        else if (answer == "Stereo" || answer == "Mono")
        {
            stereo = answer == "Stereo";
            say(sasSetSource(SOURCE, ["stereo", WIDTH * stereo]));
        }
        else if (answer == "Stop")
        {
            say(sasRemoveSource(SOURCE));
            playing = FALSE;
            llSetText("", ZERO_VECTOR, 0);
        }
        if (answer != "Stop")
        {
            menu(id);
        }
    }

    timer()
    {
        if (!playing)
        {
            return;
        }
        list source = sasGetSource(SOURCE);
        string status = value(source, "status");
        if (status == "ended")
        {
            play(track + 1);
        }
        else if (status == "fileNotFound" || status == "failed")
        {
            llOwnerSay("Jukebox: cannot play " + llList2String(tracks, track) + " (" + status + "): stopped");
            playing = FALSE;
        }
        else if (status == "notHeard")
        {
            llOwnerSay("Jukebox: this voice room does not play sound files (it needs the acoustic engine): stopped");
            playing = FALSE;
        }
        else if (llGetListLength(source) == 0)
        {
            playing = FALSE; // Removed elsewhere (the server's admin pages).
        }
    }
}
