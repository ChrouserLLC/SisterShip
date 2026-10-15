var CONFIG = {
    TitleDataKey: "TrackedPlayers",
    AdminKey: "TrackerAdmins",
    MasterAdminKey: "MasterAdminId",
    MaxTracked: 500
};

function getTitleDataJson(key) {
    var result = server.GetTitleData({ Key: key });
    var value = result.Data && result.Data.Value ? result.Data.Value : "";
    if (!value) return null;
    try {
        return JSON.parse(value);
    } catch (e) {
        return null;
    }
}

function getTitleDataRaw(key) {
    var result = server.GetTitleData({ Key: key });
    return result.Data && result.Data.Value ? result.Data.Value : "";
}

function getMasterAdminIds() {
    var value = getTitleDataRaw(CONFIG.MasterAdminKey).trim();
    if (!value) return [];
    if (value.charAt(0) === "[") {
        try { return JSON.parse(value); } catch (e) { return []; }
    }
    if (value.charAt(0) === "{") {
        try {
            var obj = JSON.parse(value);
            return obj && obj.id ? [obj.id] : [];
        } catch (e) { return []; }
    }
    return [value];
}

function isMasterAdmin(playerId) {
    return getMasterAdminIds().indexOf(playerId) !== -1;
}

function isAdmin(playerId) {
    if (isMasterAdmin(playerId)) return true;
    var admins = getTitleDataJson(CONFIG.AdminKey) || [];
    return admins.indexOf(playerId) !== -1;
}

function getDisplayName(playFabId) {
    try {
        var info = server.GetUserAccountInfo({ PlayFabId: playFabId });
        var name = info.Data.UserInfo.TitleInfo.DisplayName;
        if (name) return name;
    } catch (e) { }
    return playFabId;
}

function setTitleDataJson(key, obj) {
    server.SetTitleData({ Key: key, Value: JSON.stringify(obj) });
}

function getEmptyList() {
    return { content_creators: [], moderators: [], admins: [], owners: [] };
}

handlers.GetTrackedPlayers = function (args) {
    var data = getTitleDataJson(CONFIG.TitleDataKey);
    if (!data) {
        data = getEmptyList();
        setTitleDataJson(CONFIG.TitleDataKey, data);
    }
    if (!data.content_creators) data.content_creators = [];
    if (!data.moderators) data.moderators = [];
    if (!data.admins) data.admins = [];
    if (!data.owners) data.owners = [];
    return data;
};

handlers.SetTrackedPlayer = function (args) {
    if (!isAdmin(currentPlayerId)) throw "Not authorized - only tracker admins can add players";

    var playFabId = args.playFabId;
    var role = args.role;
    if (!playFabId) throw "playFabId is required";
    if (["content_creator", "moderator", "admin", "owner"].indexOf(role) === -1) throw "role must be content_creator, moderator, admin or owner";

    var data = getTitleDataJson(CONFIG.TitleDataKey) || getEmptyList();
    data.content_creators = data.content_creators || [];
    data.moderators = data.moderators || [];
    data.admins = data.admins || [];
    data.owners = data.owners || [];

    var otherRoles = ["content_creator", "moderator", "admin", "owner"].filter(function (r) { return r !== role; });
    for (var i = 0; i < otherRoles.length; i++) {
        data[otherRoles[i] + "s"] = data[otherRoles[i] + "s"].filter(function (p) { return p.playFabId !== playFabId; });
    }

    var list = data[role + "s"];
    var existing = list.filter(function (p) { return p.playFabId === playFabId; });
    if (existing.length === 0) {
        if (data.content_creators.length + data.moderators.length + data.admins.length + data.owners.length >= CONFIG.MaxTracked) {
            throw "Tracked player limit of " + CONFIG.MaxTracked + " reached";
        }
        list.push({ playFabId: playFabId, displayName: getDisplayName(playFabId) });
    } else {
        existing[0].displayName = getDisplayName(playFabId);
    }

    setTitleDataJson(CONFIG.TitleDataKey, data);
    return { success: true, role: role, playFabId: playFabId, tracked: data };
};

handlers.RemoveTrackedPlayer = function (args) {
    if (!isAdmin(currentPlayerId)) throw "Not authorized - only tracker admins can remove players";

    var playFabId = args.playFabId;
    if (!playFabId) throw "playFabId is required";

    var data = getTitleDataJson(CONFIG.TitleDataKey) || getEmptyList();
    var removed = false;
    var allKeys = ["content_creators", "moderators", "admins", "owners"];
    for (var i = 0; i < allKeys.length; i++) {
        data[allKeys[i]] = data[allKeys[i]].filter(function (p) {
            if (p.playFabId === playFabId) { removed = true; return false; }
            return true;
        });
    }

    setTitleDataJson(CONFIG.TitleDataKey, data);
    return { success: removed, playFabId: playFabId, tracked: data };
};

handlers.GetTrackerAdmins = function (args) {
    var admins = getTitleDataJson(CONFIG.AdminKey) || [];
    var master = getTitleDataJson(CONFIG.MasterAdminKey);
    if (typeof master === "string") master = { id: master };
    return { admins: admins, master_admin: master ? master.id : null };
};

handlers.SetTrackerAdmin = function (args) {
    if (!isMasterAdmin(currentPlayerId)) throw "Not authorized - only the master admin can manage admins";

    var playFabId = args.playFabId;
    if (!playFabId) throw "playFabId is required";

    var admins = getTitleDataJson(CONFIG.AdminKey) || [];
    var idx = admins.indexOf(playFabId);
    if (args.isAdmin && idx === -1) {
        admins.push(playFabId);
    } else if (!args.isAdmin && idx !== -1) {
        admins.splice(idx, 1);
    }
    setTitleDataJson(CONFIG.AdminKey, admins);
    return { success: true, admins: admins };
};