import 'dart:convert';

import 'package:shared_preferences/shared_preferences.dart';

/// Persists the current shopping session, offline snapshot, movement sequence
/// counters, and provisioned device credentials so a kiosk survives app restart,
/// OS kill, or power flicker on Raspberry Pi.
class SessionStore {
  static const _kSessionId = 'sare.session_id';
  static const _kCartId = 'sare.cart_id';
  static const _kUpdatedAtTicks = 'sare.session_updated_ticks';
  static const _kWeightStatus = 'sare.weight_status';
  static const _kSessionSnapshot = 'sare.session_snapshot';
  static const _kDeviceBootId = 'sare.device_boot_id';
  static const _kLastSequence = 'sare.last_sequence';
  static const _kSequenceSessionId = 'sare.sequence_session_id';
  static const _kProvisionedCartId = 'sare.provisioned_cart_id';
  static const _kHardwareToken = 'sare.hardware_token';

  Future<void> saveSession({
    required String sessionId,
    required String cartId,
    String? updatedAtTicks,
    Map<String, dynamic>? snapshotJson,
  }) async {
    final prefs = await SharedPreferences.getInstance();
    await prefs.setString(_kSessionId, sessionId);
    await prefs.setString(_kCartId, cartId);
    if (updatedAtTicks != null) {
      await prefs.setString(_kUpdatedAtTicks, updatedAtTicks);
    }
    if (snapshotJson != null) {
      await prefs.setString(_kSessionSnapshot, jsonEncode(snapshotJson));
    }
  }

  Future<({String sessionId, String cartId, String? updatedAtTicks})?>
      loadSession() async {
    final prefs = await SharedPreferences.getInstance();
    final sid = prefs.getString(_kSessionId);
    final cid = prefs.getString(_kCartId);
    if (sid == null || cid == null) return null;
    return (
      sessionId: sid,
      cartId: cid,
      updatedAtTicks: prefs.getString(_kUpdatedAtTicks),
    );
  }

  Future<void> saveSnapshot(Map<String, dynamic> snapshotJson) async {
    final prefs = await SharedPreferences.getInstance();
    await prefs.setString(_kSessionSnapshot, jsonEncode(snapshotJson));
  }

  Future<Map<String, dynamic>?> loadSnapshot() async {
    final prefs = await SharedPreferences.getInstance();
    final raw = prefs.getString(_kSessionSnapshot);
    if (raw == null || raw.isEmpty) return null;
    try {
      final decoded = jsonDecode(raw);
      if (decoded is Map<String, dynamic>) return decoded;
    } catch (_) {}
    return null;
  }

  Future<void> updateTicks(String ticks) async {
    final prefs = await SharedPreferences.getInstance();
    await prefs.setString(_kUpdatedAtTicks, ticks);
  }

  Future<void> clearSession() async {
    final prefs = await SharedPreferences.getInstance();
    await prefs.remove(_kSessionId);
    await prefs.remove(_kCartId);
    await prefs.remove(_kUpdatedAtTicks);
    await prefs.remove(_kSessionSnapshot);
    await prefs.remove(_kLastSequence);
    await prefs.remove(_kSequenceSessionId);
  }

  Future<void> saveDeviceSequence({
    required String deviceBootId,
    required int lastSequence,
    required String sessionId,
  }) async {
    final prefs = await SharedPreferences.getInstance();
    await prefs.setString(_kDeviceBootId, deviceBootId);
    await prefs.setInt(_kLastSequence, lastSequence);
    await prefs.setString(_kSequenceSessionId, sessionId);
  }

  Future<({String deviceBootId, int lastSequence, String? sessionId})?>
      loadDeviceSequence() async {
    final prefs = await SharedPreferences.getInstance();
    final bootId = prefs.getString(_kDeviceBootId);
    if (bootId == null || bootId.isEmpty) return null;
    final seq = prefs.getInt(_kLastSequence) ?? 0;
    final sid = prefs.getString(_kSequenceSessionId);
    return (deviceBootId: bootId, lastSequence: seq, sessionId: sid);
  }

  Future<void> saveProvisionedCredentials({
    required String cartId,
    required String hardwareToken,
  }) async {
    final prefs = await SharedPreferences.getInstance();
    await prefs.setString(_kProvisionedCartId, cartId);
    await prefs.setString(_kHardwareToken, hardwareToken);
  }

  Future<({String cartId, String hardwareToken})?>
      loadProvisionedCredentials() async {
    final prefs = await SharedPreferences.getInstance();
    final cid = prefs.getString(_kProvisionedCartId);
    final tok = prefs.getString(_kHardwareToken);
    if (cid == null || cid.isEmpty || tok == null || tok.isEmpty) {
      return null;
    }
    return (cartId: cid, hardwareToken: tok);
  }

  Future<void> clearProvisionedCredentials() async {
    final prefs = await SharedPreferences.getInstance();
    await prefs.remove(_kProvisionedCartId);
    await prefs.remove(_kHardwareToken);
  }

  Future<void> saveWeightStatus(String status) async {
    final prefs = await SharedPreferences.getInstance();
    await prefs.setString(_kWeightStatus, status);
  }

  Future<String?> loadWeightStatus() async {
    final prefs = await SharedPreferences.getInstance();
    return prefs.getString(_kWeightStatus);
  }
}
