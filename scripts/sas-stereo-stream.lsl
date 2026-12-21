// os-webrtc-sas: WebRTC voice for OpenSimulator using SpatialAudioServer.
// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
//
// SAS stereo stream: plays a web stream (or a file) into the voice room this object stands in, set from a menu: the
// owner touches it. Stereo sides sit either side of the prim along its green arrow (local Y); a shaped source faces its
// red arrow (local X), and with a toe-in angle each side is turned towards the middle. Linked prims named "Left Speaker"
// and "Right Speaker" are moved to where the left and right channels are heard from, and turned with them (their local
// X is taken as the way they face). Put this script in the root prim. Needs SpatialAudioServer 0.10.0 or later (shapes and range:
// with acousticmultimixer 0.5.0) and a room on the acoustic engine.

string SOURCE = "radio";
string URL = "https://example.com/stream";   // your station (or "file:NAME" for a file in the server's media folder)
float SIDE = 2.0;          // metres from the prim to each side; 0: mono, from the prim
float VOLUME = 1.0;        // 0 to 4
float RANGE = 0.0;         // metres it carries; 0: the room's
float TOE = 0.0;           // degrees each side turns towards the middle (negative: outwards); heard with a shape
string SHAPE = "everywhere";
integer playing = TRUE;

integer channel;           // menu buttons
integer boxChannel;        // text boxes, so an unanswered box cannot catch a later button
integer handle;
integer boxHandle;
string asking;             // what the open text box is for: "url" or "cone"

say(string error)
{
    if (error != "") llOwnerSay("Source: " + error);
}

// The number at the start of a button's text ("2 each", "20 m"); OpenSim's (float) gives 0 for anything after it.
float number(string text)
{
    return (float)llList2String(llParseString2List(text, [" "], []), 0);
}

// Moves the speaker prims out along the root's local Y: left +SIDE, right -SIDE, and turns them in by TOE (left clockwise,
// right anticlockwise, seen from above). Their own forward/back (X) and height (Z) offsets are kept. In mono they sit
// just beside the root, facing ahead, as the sound then comes from the root itself.
placeSpeakers()
{
    integer prims = llGetNumberOfPrims();
    if (prims < 2) return;
    vector root = llList2Vector(llGetLinkPrimitiveParams(LINK_ROOT, [PRIM_SIZE]), 0);
    integer i;
    for (i = 2; i <= prims; ++i)
    {
        string name = llGetLinkName(i);
        if (name == "Left Speaker" || name == "Right Speaker")
        {
            list p = llGetLinkPrimitiveParams(i, [PRIM_POS_LOCAL, PRIM_SIZE]);
            vector at = llList2Vector(p, 0);
            float y = SIDE;
            float turn = -TOE;
            if (SIDE <= 0) { y = root.y / 2 + llList2Vector(p, 1).y / 2; turn = 0; }
            if (name == "Right Speaker") { y = -y; turn = -turn; }
            llSetLinkPrimitiveParamsFast(i, [PRIM_POS_LOCAL, <at.x, y, at.z>,
                PRIM_ROT_LOCAL, llEuler2Rot(<0, 0, turn * DEG_TO_RAD>)]);
        }
    }
}

string rangeText()
{
    if (RANGE <= 0) return "the room's";
    return (string)((integer)RANGE) + " m";
}

menu(key who, string text, list buttons)
{
    llListenRemove(handle);
    handle = llListen(channel, "", who, "");
    llSetTimerEvent(120);
    llDialog(who, text, buttons, channel);
}

textBox(key who, string what, string text)
{
    asking = what;
    llListenRemove(boxHandle);
    boxHandle = llListen(boxChannel, "", who, "");
    llSetTimerEvent(120);
    llTextBox(who, text, boxChannel);
}

mainMenu(key who)
{
    string play = "Pause";
    if (!playing) play = "Play";
    string sides = (string)SIDE + " m from the prim";
    if (SIDE <= 0) sides = "mono";
    menu(who, "Playing: " + URL + "\nShape: " + SHAPE + ", range: " + rangeText() +
        "\nSides: " + sides + ", toe-in " + (string)((integer)TOE) + "°, volume " + (string)VOLUME,
        ["Status", "Stream…", "Done", "Shape…", "Range…", "Sides…", play, "Restart", "Volume…", "Angle…"]);
}

string status()
{
    list s = sasGetSource(SOURCE);
    if (s == []) return "no source (yet)";
    integer i = llListFindList(s, ["status"]);
    string text = llList2String(s, i + 1);
    i = llListFindList(s, ["seconds"]);
    if (i >= 0) text += ", " + (string)((integer)llList2Float(s, i + 1)) + " s in";
    i = llListFindList(s, ["stereo"]);
    if (i >= 0 && llList2Float(s, i + 1) > 0) text += ", stereo " + (string)llList2Float(s, i + 1) + " m wide";
    return text;
}

default
{
    state_entry()
    {
        channel = -1 - (integer)llFrand(1000000000);
        boxChannel = channel - 1;
        if (llGetLinkNumber() > 1) llOwnerSay("Put this script in the root prim: the sound follows the prim it is in.");
        say(sasSetSource(SOURCE, ["url", URL, "volume", VOLUME, "stereo", SIDE * 2, "shape", SHAPE,
            "range", RANGE, "toein", TOE, "playing", TRUE]));
        placeSpeakers();
        llOwnerSay("Playing " + URL + ". Touch me for the menu.");
    }

    touch_start(integer n)
    {
        if (llDetectedKey(0) == llGetOwner()) mainMenu(llDetectedKey(0));
    }

    changed(integer change)
    {
        if (change & CHANGED_LINK) placeSpeakers();   // a speaker linked or renamed and relinked
    }

    listen(integer ch, string name, key id, string m)
    {
        if (ch == boxChannel)
        {
            string what = asking;
            asking = "";
            llListenRemove(boxHandle);
            m = llStringTrim(m, STRING_TRIM);
            if (m != "" && what == "url")
            {
                URL = m;
                playing = TRUE;
                say(sasSetSource(SOURCE, ["url", URL, "playing", TRUE]));
            }
            else if (m != "" && what == "cone")
            {
                string error = sasSetSource(SOURCE, ["cone", m]);
                say(error);
                if (error == "") SHAPE = "custom";
            }
            mainMenu(id);
            return;
        }

        if (m == "Done") { llListenRemove(handle); llSetTimerEvent(0); return; }
        else if (m == "Back") { }
        else if (m == "Play" || m == "Pause")
        {
            playing = (m == "Play");
            say(sasSetSource(SOURCE, ["playing", playing]));
        }
        else if (m == "Restart") { playing = TRUE; say(sasSetSource(SOURCE, ["restart", TRUE, "playing", TRUE])); }
        else if (m == "Status") llOwnerSay("Status: " + status());
        else if (m == "Stream…")
        {
            textBox(id, "url", "The stream's address (http/https, .m3u or .pls), or file:NAME.\nNow: " + URL);
            return;
        }
        else if (m == "Shape…")
        {
            menu(id, "Shape: how it sounds from different sides. A shaped source faces my red arrow.\n" +
                "everywhere: the same all round\nspeaker: quieter and duller behind\nhorn: a narrow beam\n" +
                "custom: your own cone", ["everywhere", "speaker", "horn", "custom…", "Back"]);
            return;
        }
        else if (m == "everywhere" || m == "speaker" || m == "horn")
        {
            SHAPE = m;
            say(sasSetSource(SOURCE, ["shape", SHAPE]));
        }
        else if (m == "custom…")
        {
            textBox(id, "cone", "Four numbers: INNER OUTER LEVEL CUTOFF\nFull level within INNER degrees of the way it faces; " +
                "beyond OUTER degrees, LEVEL (0 to 1) and a low-pass at CUTOFF Hz (20000: none).\nA speaker is: 90 220 0.3 3000");
            return;
        }
        else if (m == "Range…")
        {
            menu(id, "How far it carries (now " + rangeText() + ").",
                ["5 m", "10 m", "20 m", "30 m", "50 m", "100 m", "200 m", "room's", "Back"]);
            return;
        }
        else if (m == "room's" || llGetSubString(m, -2, -1) == " m")
        {
            RANGE = number(m);   // "room's" gives 0
            say(sasSetSource(SOURCE, ["range", RANGE]));
        }
        else if (m == "Sides…")
        {
            menu(id, "How far each side is from me (now " + (string)SIDE + " m), along my green arrow. Mono: one sound, from me.",
                ["mono", "0.5 each", "1 each", "2 each", "3 each", "5 each", "8 each", "12 each", "Back"]);
            return;
        }
        else if (m == "mono" || llGetSubString(m, -5, -1) == " each")
        {
            SIDE = number(m);    // "mono" gives 0
            say(sasSetSource(SOURCE, ["stereo", SIDE * 2]));
            placeSpeakers();
        }
        else if (m == "Angle…")
        {
            menu(id, "Toe-in (now " + (string)((integer)TOE) + "°): how far each side turns towards the middle. " +
                "Negative turns them outwards. Heard with a shape other than everywhere.",
                ["-20°", "-10°", "0°", "5°", "10°", "15°", "20°", "30°", "45°", "Back"]);
            return;
        }
        else if (llGetSubString(m, -1, -1) == "°")
        {
            TOE = number(llGetSubString(m, 0, -2));
            say(sasSetSource(SOURCE, ["toein", TOE]));
            placeSpeakers();
        }
        else if (m == "Volume…")
        {
            menu(id, "Volume (now " + (string)VOLUME + "; 1 = as it comes).",
                ["0.25", "0.5", "0.75", "1", "1.5", "2", "3", "Back"]);
            return;
        }
        else if (number(m) > 0)
        {
            VOLUME = number(m);
            say(sasSetSource(SOURCE, ["volume", VOLUME]));
        }
        mainMenu(id);
    }

    timer()
    {
        llListenRemove(handle);
        llListenRemove(boxHandle);
        asking = "";
        llSetTimerEvent(0);
    }

    on_rez(integer p) { llResetScript(); }
}
