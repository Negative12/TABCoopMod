namespace TABCoopMod.Core
{
    /// <summary>
    /// Centralized dictionary of Eazfuscator.NET obfuscated type, method, and field names
    /// in TheyAreBillions.exe (v1.0.14.29 x64), with runtime profile switching for
    /// JKstring's TABModLoader (AX.ModLoader) deobfuscated runtime.
    /// NEVER hardcode #=z... strings outside this class!
    /// See docs/03_REVERSE_ENGINEERING_MAP.md for full documentation.
    /// </summary>
    public static class ObfuscatedSymbols
    {
        public static bool IsModLoaderProfileApplied { get; private set; }

        // ====================================================================
        // 1. Top-Level Core Systems
        // ====================================================================
        public static string Type_ZXGame             = "#=z4RevDP3eECXqXS6JRA==";
        public static string Type_ZXSystem           = "#=zsW2J3r72Cu83";
        public static string Type_ZXSystemGameLevel  = "#=zxRcpu6e7NYzT7tGWqPjpOkc=";
        public static string Type_ZXSystemMainMenu   = "#=zLs$VX1eoAapVflmW_w==";
        public static string Type_ZXSystemCampaign   = "#=zUsJtyOzSfYDnqdeHjCSzszBbekLj";
        public static string Type_ZXSystemMapLayers  = "#=zJme8KFhmikprnkg_2CDeiQE=";
        public static string Field_MapLayers_Current        = "#=zQFWYIvs=";
        public static string Field_MapLayers_VisibleCells   = "#=z69ntQguW1qCr";
        public static string Field_MapLayers_VisibleBackBuf = "#=z7sWPJNagVkip";
        public static string Field_MapLayers_ExploredCells  = "#=zwJQaMvq$T3G4";
        public static string Type_ZXSystemAudio      = "#=zJYbPa4gP2VI16zEh5y2Zxew=";
        public static string Type_ZXSystemBuilder    = "#=z5Ns_eH8ENLF7HFU5mg==";
        public static string Type_ZXSteamManager     = "#=z3Zxcp6RwVCZHa9xpeg==";
        public static string Type_ZXMessageBoxHelper = "#=zzi2cl4h1HYA5cX8aaw==";
        public static string Type_ZXFontCatalog      = "#=zqZKzsA47yWa6";

        // ====================================================================
        // 2. Universal Singleton Getter Name
        // ====================================================================
        public static string Method_GetCurrentSingleton = "#=zuartwoo=";

        // ====================================================================
        // 3. ZXGame Members
        // ====================================================================
        public static string Field_ZXGame_AllCommandsList       = "#=zCj$vlp8=";
        public static string Method_ZXGame_Localize             = "#=zBYC_Wew=";
        public static string Method_ZXGame_GetSavesDirectory    = "#=zND5ul2zfzAnWdSnC0A==";
        public static string Method_ZXGame_WriteSaveFile        = "#=zMtGuEM2lBSlZ5BGWvg==";
        public static string Method_ZXGame_ReadSaveFile         = "#=z3YFOTVtBw_rT7oSQRA==";
        public static string Method_ZXGame_SaveGameFlow         = "#=zSV0_oCta8rEv";
        public static string Method_ZXGame_LoadGameAndEnter     = "#=z9IpK6P4YlW8GIY7olg==";
        public static string Method_ZXGame_IsSaveLoadable       = "#=zGQN$8GM48urIpvI5bA==";
        public static string Method_ZXGame_ShowMayorSelection   = "#=zcITiOSD6YNmD";
        public static string Method_ZXGame_ShowSelectedMayors   = "#=zx3_1WsJs4Dyck79oqg==";
        public static string Method_ZXGame_ReturnToMainMenu     = "#=zqF2tlklT$8RE";
        public static string Field_ZXGame_LoadingFadeObj        = "#=zbvwh$ickzalV";
        public static string Method_ZXGame_IsMultiplayer        = "#=zB3Vhdin5PerfrubjO4AblAA=";
        public static string Method_ZXGame_SetPlayerMode        = "#=znDPORUoLfC4p";
        public static string Field_ZXGame_StartupFadeActive     = "#=zTkvm$fc5hNvM";
        public static string Field_ZXGame_LoadingSaveGame       = "#=zAVyuAmKGGVLXLOjjSQ==";
        public static string Field_ZXGame_WaitCursorCount       = "#=z4GoTu3vYw0EXC1201A==";
        public static string Method_ZXGame_EndWaitCursor        = "#=zIB5ucfBCe7G8";

        // ====================================================================
        // 4. ZXSystemMainMenu (ZXSystem_StartScreen) Members
        // ====================================================================
        public static string Field_MainMenu_GridLayout          = "#=zUM4xl3ca4QS35TzMAg==";
        public static string Field_MainMenu_CategoryButtonsDict = "#=zyDj$brKr7icb";
        public static string Field_MainMenu_ReadyForInput       = "#=zBObIu5ds9WvT";
        public static string Field_MainMenu_ContinueButton      = "#=zYxOmgpMMO3Yb";
        public static string Method_MainMenu_SwitchCategory     = "#=zp8c19tQ=";
        public static string Method_MainMenu_OnLoadComplete     = "#=zwK_pUIeRBpbp";
        public static string Method_MainMenu_OnContinueLoad     = "#=z90VC8V_3LX2x";
        public static string Method_MainMenu_OnNewCampaign    = "#=zUqzZWpz$nDP$YuNgQdAZhUE=";
        public static string Method_MainMenu_OnNewSurvival      = "#=zxd3DE94B60Abw_zkg7L488DfPg5s";
        public static string Method_MainMenu_OnCustomMap        = "#=zDnLtRmxOqjXPh5h9_Q==";
        public static string NestedEnum_MainMenu_TMenuCategory  = "TMenuCategory";

        // ====================================================================
        // 5. ZXSystemGameLevel Members
        // ====================================================================
        public static string Field_LevelSys_OWorld              = "#=zdQcz$vrrI8YR";
        public static string Field_LevelSys_PendingCommand      = "#=z0o_eM4o=";
        public static string Field_LevelSys_PendingTarget       = "#=zsP3wQ40=";
        public static string Field_LevelSys_MouseWorldPos       = "#=zetgfbFxpsSuV";
        public static string Field_LevelSys_MouseWorldCell      = "#=zMaiMxP6Lfc1s";
        public static string Field_LevelSys_MouseEntity         = "#=z_QMU7SQiIBfj";
        public static string Field_LevelSys_BuildAreaCursor     = "#=zZ$S0aaS3NQsgmtkOww==";
        public static string Field_LevelSys_CommandsManager     = "#=z4cHfUtNBoiM8";
        public static string Field_LevelSys_SelectionManager    = "#=zCJSdEwbGvSqa";
        public static string Field_LevelSys_PauseButton         = "#=z1pCAbqKOgI6v";
        public static string Field_LevelSys_MiniMap             = "#=zFVczThlAAVvq";
        public static string Field_LevelSys_CameraIntroAnim     = "#=zfFXkD0aj1o9gF76ANQ==";
        public static string Field_LevelSys_HudRoot             = "#=zNjT9FdpMLDa2";
        public static string Field_LevelSys_IntroStartTime      = "#=zIOUagVzqxvgnQeV3rA==";
        public static string Method_LevelSys_SetCameraArea      = "#=zTPyBK8tWy$hm";

        public static string Method_LevelSys_InitLevel          = "#=zmTU4kueQctVr";
        public static string Method_LevelSys_OnLevelLoadComplete = "#=zwK_pUIeRBpbp";
        public static string Method_LevelSys_ShowWonderCompleted = "#=zt0ix_4G8xUnfVBHt8A==";
        public static string Method_LevelSys_OnSceneRightClick  = "#=zGxTz6vGn2dxDprCE7A==";
        public static string Method_LevelSys_OnSceneLeftClick   = "#=zX9V39sQYkQxr95dJ7A==";
        public static string Method_LevelSys_ExecutePendingCmd  = "#=zN0jTYBQMVgRf";
        public static string Method_LevelSys_GroupMoveSelected  = "#=zQp2M56bpPd9jmiNkVA==";
        public static string Method_LevelSys_AssignGroupMove    = "#=zgn6bDkSd9MGS3$WvAQ==";
        public static string Method_LevelSys_ShowGroundIndicator= "#=znoo7TyEtVemrA_J6FQ==";
        public static string Method_LevelSys_OpenGameMenu       = "#=zzka5dmAa0T2CCA26KA==";
        public static string Method_LevelSys_ShowTopBanner      = "#=zhWLC3K8=";
        public static string Method_LevelSys_EnqueueNotification= "#=zYWs2Gv9F3GD5";
        public static string Method_LevelSys_RefreshCmdPanel    = "#=zR1qHCYY=";
        public static string Method_LevelSys_MarkSelectionChanged = "#=zGs05O7o=";
        public static string Method_LevelSys_RefreshSelectionGroupsHud = "#=zOAZllFnsly4T";
        public static string Method_LevelSys_ClearPendingBuildMode = "#=z$xo$17_AskhgfUuy9Epz5JQ=";
        public static string Method_LevelSys_TriggerGameEnd     = "#=zIoSB3Q$9ZjUF";
        public static string Method_LevelSys_ShowSurvivalEnd    = "#=zuY2pslm6MYCZNwXKL0J6wWQ=";
        public static string Method_LevelSys_ShowCampaignEnd    = "#=z50KAckqpQjxWzdXGV4uLSoo=";
        public static string Field_LevelSys_GameEndedFlag       = "#=zbcjZqBFFSY96";

        // ====================================================================
        // 6. ZX.Commands.ZXCommand & Build & Train Members
        // ====================================================================
        public static string Method_ZXCommand_GetById           = "#=zqRskexw=";
        public static string Method_ZXCommand_GetByName         = "#=z4koKvss=";
        public static string Method_ZXCommand_GetGeneric        = "#=z5pCZsgI=";
        public static string Method_ZXCommand_Execute           = "#=zfmgzkuw=";
        public static string Method_ZXCommand_CanExecute        = "#=zKc8Kpc_EaFhf";
        public static string Method_ZXCommand_IsVisible         = "#=zXAX1VeKTLe7O";
        public static string Method_ZXCommand_GetResourcesCost  = "#=zcPu1$70ruiRE";
        public static string Method_ZXCommand_CancelExecution   = "#=z9whD4sw=";
        public static string Method_ZXCommand_GetTitle          = "#=zRIE20Dk=";
        public static string Method_ZXCommand_GetDescription    = "#=zN6RTGJU=";
        public static string Method_ZXCommand_GetIcon           = "#=z03r0ANZ63gzr";
        public static string Method_ZXCommand_GetHelp           = "#=zBe_DERidxpqJ";
        public static string Field_ZXCommand_ErrorMsg           = "#=z4gwFgFCco_Z9";
        public static string Method_ZXCommand_MaxInstancesMsg   = "#=zQOgERcimkg66hyHMjQ==";
        public static string Method_ZXCommand_MinColonistsMsg   = "#=zDQX8VmKT1e9ju0gYxgEDh81ZJmej";
        public static string Method_ZXCommand_OnEnqueue         = "#=z2HSlEXo=";
        public static string Method_ZXCommand_OnDequeue         = "#=zpp4L3hE=";
        public static string Type_ContractMercenary             = "ZX.Commands.ContractMercenary";
        public static string Type_Interact                      = "ZX.Commands.Interact";
        public static string Type_TheInn                        = "ZX.Entities.TheInn";
        public static string Method_TheInn_GetMercenaries       = "#=zsHCRSAjADbRATwM37ZifboM=";
        public static string Method_Build_PlaceBuilding         = "#=zBTwSMLo=";
        public static string Method_BuildOrTrain_GetForType     = "#=zQ4lx63I=";

        // Mayor (ZX.ZXMayor)
        public static string Field_ZXMayor_Registry             = "#=zoTuFkHI=";
        public static string Method_ZXMayor_Apply               = "#=zPTw8CXGE0RqF";
        public static string Method_ZXMayor_GetColonistsPerLevel = "#=zKoAL_0mX1HQ$MX4xl4QSR18=";

        // ====================================================================
        // 7. ZX.Entities.ZXEntity & Components (CCommandable, CSelectable, CLife)
        // ====================================================================
        public static string Method_ZXEntity_GetCommandable     = "#=zkK_YqS85HrT3g75MJrlvMYo=";
        public static string Method_ZXEntity_GetSelectable      = "#=zTXZoQFXOaWH7";
        public static string Method_ZXEntity_Unselect           = "#=zIypU1vOCzKav";
        public static string Method_ZXEntity_SpawnInfectedUnits = "#=z_IXLMWUM6hFWp6KjLg==";
        public static string Method_ZXEntity_DetectCellWithActivity = "#=zNLBMDZtSEulr";
        public static string Method_ZXEntity_IsOppositeNature   = "#=zyqIcAEeeAjQu";
        public static string Type_CUnitsHolder                  = "ZX.Components.CUnitsHolder";
        public static string Method_CUnitsHolder_LayoutUnits    = "#=z$u_Vq_TD1u1$HY7FEWzXbL0=";
        public static string Method_LevelState_SpawnOverflowPickable = "#=z1IJD3jdQHb0_U6q0SvO_li0=";
        public static string Method_ZXCommand_ApplyDamageToTarget    = "#=zySWFpQVBW8aiJpKOR5RMuUQ=";
        public static string Method_ZXCommand_GetTargetsInAttackArea = "#=zTtz1ERAsknELX0Zr0A==";
        public static string Method_ZXEntity_GetLife            = "#=zS6TvFuwF_68l";
        public static string Method_ZXEntity_GetMovable         = "#=zCv3n3xlGOMilHuHlHA==";
        public static string Method_ZXEntity_GetDefaultParams   = "#=zcODCID3ur9P9";
        public static string Method_ZXEntity_RefreshBodyMask    = "#=zIypU1vOCzKav";
        public static string Method_Zombie_OnAttacked           = "#=zYgT24UvF4uULJ_0tEQ==";
        public static string Type_CEntityWatcher                = "ZX.Components.CEntityWatcher";
        public static string Method_CEntityWatcher_UpdateWatch  = "#=zeRH0JCyR0JcPKUO3SQ==";
        public static string Method_CEntityWatcher_GetWallInRoute = "#=zqyVWs5Nb64VULfbWHg==";
        public static string Method_CEntityWatcher_AlertOnAttack  = "#=zXrMC4kibLpjfUD8$VHAoA1I=";
        public static string Field_CEntityWatcher_TargetMask    = "#=zQuhHE0hijiPHtz8vfQ==";
        public static string Field_CEntityWatcher_TargetEntity  = "#=zzHNTi1HK7zWIwekjb$Gg3RtTI7SD";

        public static string Method_CCommandable_GetCurrentCmd  = "#=zE83e_h4=";
        public static string Method_CCommandable_SetCurrentCmd  = "#=zQKpiMFU=";
        public static string Method_CCommandable_EnqueueOrder   = "#=zRQYIK_o=";
        public static string Method_CCommandable_CancelQueueAt  = "#=z8g7GC7xLrr8j";
        public static string Method_CCommandable_CancelCurrent  = "#=zWGiN6nrTv8Dp";
        public static string Method_CCommandable_AdvanceQueue   = "#=zrz2EI1A=";
        public static string Field_CCommandable_Command         = "#=z8dbvOmM=";
        public static string Field_CCommandable_Target          = "#=zyCiF7Lo=";
        public static string Field_CCommandable_ShouldUpdateCmd = "#=zu9BgZBFyR1Zo";

        public static string Field_CSelectable_SelectedList     = "#=zIiHCgn_odqH7";
        public static string Method_CSelectable_GetPrimary      = "#=zM3nhRXPdWdhx";
        public static string Method_CSelectable_UnselectAll     = "#=zClknEUY73pQc";
        public static string Method_CSelectable_UpdateIluminator = "#=z$sYd05nFYjxhpJKILQ==";

        public static string Field_CMovable_PendingPathRequest  = "#=ziMavkfK9ZJji";
        public static string Field_CMovable_PathList            = "#=zzsKawqw=";
        public static string Field_CMovable_PendingPathResult   = "#=zdzxO_Le$3wwY";
        public static string Field_CMovable_LastEvaluatedTarget = "#=z9JIKTWpp7Yq$MVAAK977uS0=";
        public static string Field_CMovable_DirectPathFlag      = "#=zSn7ypXwbKMSi";
        public static string Field_CMovable_StuckTimestamp5s    = "#=zIcpgASVVZpVq3ur8uCzNHoM=";
        public static string Field_CMovable_StuckTimestamp2s    = "#=zgQLBwgYMBH0w15XR0cWoqno=";
        public static string Field_CMovable_StuckTimestamp1s    = "#=zaIOJo_FMSU1cBm0kAIUFOzk=";
        public static string Field_CMovable_StuckPos5s          = "#=z8BGn9SnExPRHqAiK_w==";
        public static string Field_CMovable_StuckPos2s          = "#=zt8yoVXr7doD5Ke06Iw==";
        public static string Field_CMovable_StuckPos1s          = "#=zbYpnq3TljneBUz0mNg==";
        public static string Field_CMovable_StopMassA           = "#=ztoD9Hc86sR5Q";
        public static string Field_CMovable_StopMassB           = "#=z$2WF3a6iUn24jT5T6A==";
        public static string Method_CMovable_FindPath           = "#=zUPt0E_k=";
        public static string Method_CMovable_CheckJumping       = "#=zMgpsCOScDEumTw2atg==";
        public static string Method_CMovable_MoveTo             = "#=zi4HgedM=";
        public static string Method_CMovable_GetNextCell        = "#=zyRp4Y9IqSiCU";
        public static string Method_CMovable_Stop               = "#=zUop5koAFnUhJ";

        public static string Method_CBehaviour_GetPerformFullReset = "#=zQ7EFlnErl4i5ynswrQ==";
        public static string Method_CBehaviour_SetPerformFullReset = "#=zhPQK_m4yjl9wB_DGFw==";
        public static string Method_CBehaviour_SetPerformResetMem  = "#=zXeRMQqKCGSFidmsp4w==";
        public static string Method_CBehaviour_OnUpdate            = "#=z5GPRaBw=";

        // ====================================================================
        // 8. ZX.ZXLevelState Members
        // ====================================================================
        public static string Method_ZXLevelState_SaveTimeState  = "#=zQXHqcVh9mGZZ";
        public static string Method_ZXLevelState_RestoreTime    = "#=zF1YHTRUZSNRa";
        public static string Method_ZXLevelState_ConsumeRes     = "#=z5YtS5bwlM1kX";
        public static string Method_ZXLevelState_RefundRes      = "#=zG0slAM4=";
        public static string Method_ZXLevelState_CanAffordRes   = "#=zh4x6WKNtqKnr";
        public static string Method_ZXLevelState_AvailFood      = "#=z7SWdP68KoEfdgSB1Ww==";
        public static string Method_ZXLevelState_AvailWorkers   = "#=z1GVm3ppkkMeC";
        public static string Method_ZXLevelState_AvailEnergy    = "#=zkqSYgCu1efoDkViT0w==";
        public static string Method_ZXLevelState_GetDXLevel     = "#=zOHDY2QTzgRSB";
        public static string Method_ZXLevelState_ConsumeBonus   = "#=z0b0u0bUCzEHXjLBj5A==";
        public static string Method_ZXLevelState_GetBonusCount  = "#=zBoOUVPKgrQd5bNC4RA==";
        public static string Method_ZXLevelState_GetSelectionGroups = "#=zjt55PivoReTlHchOXA==";
        public static string Method_ZXLevelState_RecalcResources = "#=zgW9mPqUC4s5b";
        public static string Field_LevelState_Wood              = "#=z7B6S4Sy2cfMB";
        public static string Field_LevelState_Stone             = "#=zmeRyIHKzw5Wa";
        public static string Field_LevelState_Iron              = "#=z4eMPvDrfJ8a8";
        public static string Field_LevelState_Oil               = "#=zblsCLsuBmakA";
        public static string Field_LevelState_Gold              = "#=zzOFOrHo=";
        public static string Method_LevelState_GetEnableRecalc  = "#=zv7139RDgRLf_PO97vA==";
        public static string Method_LevelState_SetEnableRecalc  = "#=zHvnkp4e5mPxDjXPACA==";

        // ====================================================================
        // 9. GUI & MessageBox Helpers
        // ====================================================================
        public static string Method_MsgBox_ShowAlert            = "#=zcvkFXLt$qEo6";
        public static string Method_MsgBox_ShowOkCancel         = "#=zy6vF6BSAUKyT";
        public static string Method_MsgBox_ShowYesNo            = "#=zFNDB6pz7Wqg3";
        public static string Method_MsgBox_ShowInputBox         = "#=znd_PcbSNuH79";
        public static string Method_MsgBox_ShowListSelector     = "#=zYjeCpah9Jpv2S1i8lQ==";
        public static string Method_MsgBox_GetPlainTextRenderer = "#=zth32r9N3TXbR";

        public static string Method_ZXWindow_AddBottomButton    = "#=zJMx0W0Q=";
        public static string Method_ZXWindow_ShowWindow         = "#=zyruJg$0=";
        public static string Method_ZXWindow_CloseWindow        = "#=zePbLN$s=";
        public static string Type_ZXFontCatalogFonts            = "#=zqZKzsA47yWa6+#=zrtNti8Q=";
        public static string Method_Font_Heading                = "#=z135pFLu2OAFw";
        public static string Method_Font_Secondary              = "#=zwi063I7$xiwT";
        public static string Method_Font_Body                   = "#=zKEARtzqGim$i";
        public static string Method_Font_Plain                  = "#=z1tQEbFB9gJlB";
        public static string Method_OMiniMap_PingCell           = "#=zvr$ku1Q=";
        public static string Method_SteamMgr_RunCallbacks       = "#=zVnIv8xS3EOZr";
        public static string Field_ZXButtonSteam_Label          = "#=zMUT$V2s=";
        public static string Type_VisualEffects                 = "#=zg10wm6mM9hhx";

        // ====================================================================
        // 10. ZXSystemAudio Synchronous Sound Playback
        // ====================================================================
        public static string Field_Audio_Current              = "#=zQFWYIvs=";
        public static string Method_Audio_PickFromList        = "#=zas_QVHmVp4jw4ljVfQ==";
        public static string Method_Audio_PickWeightedVoice   = "#=zGKbBBAxDUE94EUjCrw==";
        public static string Method_Audio_StartAmbient        = "#=zbJZeOtklBmAP9GRRRA==";
        public static string Method_Audio_PlayUnique          = "#=zEdvWTpVsmit5o27Ihg==";
        public static string Method_Audio_PlayEntitySound     = "#=zSH8FzcZvhKUrpnRPVw==";
        public static string Method_Audio_PlayPosSound        = "#=zOgrlHVlq5fSBuzdvAQ==";
        public static string Method_Audio_PlayPosSound3D      = "#=zax3sPZAXipzMtWW$kMS6B58=";
        public static string Method_Audio_Play2DSound         = "#=zoEMwpnZ2M_6d";
        public static string Method_Audio_PlayNamed2DSound    = "#=z_mJawUihZGwsBo$jFQ==";
        public static string Method_Audio_PlayNotification    = "#=z1J0LzK2PeziK";

        // ====================================================================
        // 11. ZX.Systems.SysColonists Deterministic Reset
        // ====================================================================
        public static string Type_SysColonists                = "ZX.Systems.SysColonists";
        public static string Field_SysColonists_Cursor        = "#=zUJ8sfNZq6x5U";
        public static string Field_SysColonists_List          = "#=zTsexjauQRm5IZtGeraXJooM=";
        public static string Method_SysColonists_GetCurrent   = "#=zuartwoo=";
        public static string Method_SysColonists_RebuildList  = "#=zt0FcM$Mg6$EPDdIcLavKxd4=";

        // ====================================================================
        // 12. BHFarmer Deterministic Wheat Cell Selection
        // ====================================================================
        public static string Type_TerrainSystem               = "#=zDB$fZzE4fVJzNeDCt$4XVmDIV3Ul";
        public static string Method_TerrainSystem_GetCurrent  = "#=zuartwoo=";
        public static string Prop_TerrainSystem_Cells         = "TerrainResourceCells";
        public static string Type_ZXBehaviour                 = "ZX.Behaviours.ZXBehaviour";
        public static string Field_ZXBehaviour_PickFarmCell   = "#=zK2CGzIZdW6uI$Q9jPNxMDPs=";
        public static string Method_BData_GetOwner            = "#=zHKPHAW92Cyls";
        public static string Method_ZXEntity_GetParams        = "#=zcODCID3ur9P9";

        // ====================================================================
        // 13. Zombie Aggro / Alerting State (for Desync Tolerance)
        // ====================================================================
        public static string Type_Zombie                      = "ZX.Entities.Zombie";
        public static string Method_ZXEntity_GetBehaviour     = "#=zrPViR3ZjTZsjVndIuu8$9io=";
        public static string Field_BData_TargetRef            = "#=zP9AEykk6714q";
        public static string Method_ZXEntity_CanPlaceAtCell   = "#=z2IRuTX3OAzJgkAHNDKW65bN9UxnV";
        public static string Method_ZXEntity_CanPlaceAtCenter = "#=zHioNf2xvLKIpURojtg==";
        public static string Field_ZXEntity_PlaceErrorMsg     = "#=zBxlP89cKac0BdPTTLQ==";
        public static string Method_ZXEntity_UpdateCellPosition = "#=zthu8vuk=";

        // ====================================================================
        // 14. Mayor Choosing State on ZX.ZXLevelState
        // ====================================================================
        public static string Method_ZXLevelState_IsChoosingMayor  = "#=zL2Yzn7nYwjqmjuOHNGOPtmw=";
        public static string Method_ZXLevelState_SetChoosingMayor = "#=zNc5a0Zvt_w5ui5CfZqiEAkE=";

        // ====================================================================
        // 15. Random Survival Map Generator & Balance Scaling
        // ====================================================================
        public static string Type_MapGenerator                  = "#=zyl_NPjjlA7DRfVtsRJCX1kN4BxSr";
        public static string Method_MapGenerator_Generate       = "#=zEzgd90E=";
        public static string Type_ZXRandomLevelParams           = "ZX.GameSystems.ZXRandomLevelParams";
        public static string Type_ZXMapTheme                    = "ZX.GameSystems.ZXMapTheme";
        public static string Method_ZXMapTheme_GetThemes        = "#=z4k5FO$EclQhr";
        public static string Type_ZXLevelExtension              = "ZX.GameSystems.ZXLevelExtension";
        public static string Type_ZXMapDrawer                   = "ZX.GameSystems.ZXMapDrawer";
        public static string Method_ZXMapDrawer_Apply           = "#=zl2XxwLg=";
        public static string Method_ZXMapDrawer_GetTheme        = "#=zdOGPDkb1HWU5";
        public static string Type_ZXGameConfiguration           = "ZX.ZXGameConfiguration";
        public static string Field_ZXGameConfig_GrassQuality    = "#=zPuWkRr5PFj8BYx6eOA==";
        public static string Type_ZXLevelEvent                  = "ZX.GameSystems.ZXLevelEvent";
        public static string Method_ZXLevelEvent_ScalePopulation = "#=z0XSLMcBEuHC4";
        public static string Method_ZXLevelEvent_Create          = "#=zEzgd90E=";
        public static string Method_ZXLevelEvent_ScaleTime       = "#=z6sbTOMQ=";
        public static string Type_CommandCenter                 = "ZX.Entities.CommandCenter";
        public static string Type_Ranger                        = "ZX.Entities.Ranger";
        public static string Type_SoldierRegular                = "ZX.Entities.SoldierRegular";
        public static string Method_LevelSys_CapturePanorama    = "#=z5NVIUf3bnsHNNo8FfA==";
        public static string Method_LevelSys_EnterGameView      = "#=zwK_pUIeRBpbp";
        public static string Method_ZXGameState_SetCurrent      = "#=z2SXmL2Q=";
        public static string Method_ZXLevelState_SetCurrent     = "#=z2SXmL2Q=";
        public static string Method_ZXLevelState_PreInit        = "#=zF1YHTRUZSNRa";
        public static string Method_ZXGame_ResetWorldState      = "#=zFi4bPug=";
        public static string Method_ZXGame_AsyncTransition      = "#=z9DPDdq9qP9lZ";
        public static string Type_ProgressWindowHelper          = "#=zzi2cl4h1HYA5cX8aaw==";
        public static string Field_ProgressWindow_Current       = "#=z9gBNlmJCE1ly";
        public static string Field_LevelSys_IntroCinematic      = "#=zfFXkD0aj1o9gF76ANQ==";
        public static string Field_LevelSys_ScreenAnim          = "#=z40N_lqqB8daJ";

        // ====================================================================
        // 16. Keyboard Bindings Manager
        // ====================================================================
        public static string Type_KeyboardBindingsManager       = "#=zyMMweQL9LzVp8ZCJ7w==";
        public static string Method_Keyboard_IsKeyForCommand    = "#=zRtXKxIY=";

        // ====================================================================
        // 17. Phase 1 Async-Align Noise & Desync Isolation Symbols
        // ====================================================================
        public static string Type_Colonist                      = "ZX.Entities.Colonist";
        public static string Type_Building                      = "ZX.Entities.Building";
        public static string Method_Building_SpawnColonists     = "#=z0RIVd3YfBl848VD92A==";
        public static string Field_Building_EnhancerCacheIter   = "#=zlFi$Ybidu8UdzEFiptU0xNuJEJ7o";
        public static string Type_OCellAreaCursor               = "ZX.GUI.OCellAreaCursor";
        public static string Field_OCellAreaCursor_LastEnergyCell = "#=zOgOjDSANK0WHtgVX_wzbxBg=";
        public static string Method_OCellAreaCursor_ClearEnergyPreview = "#=zglihyOZQi982dUVN0g==";
        public static string Method_OCellAreaCursor_UpdateVisual = "#=zwffgY1s=";

        // ====================================================================
        // 18. Phase 2 & 3 Async Delta Patching Symbols
        // ====================================================================
        public static string Type_ZXOrder                       = "ZX.Commands.ZXOrder";
        public static string Type_CBuildable                    = "ZX.Components.CBuildable";
        public static string Method_Building_RecalcResources    = "#=z3rO8Jok=";
        public static string Method_Structure_UpdateEnabled     = "#=zUBPru1Ew_PxN";
        public static string Method_LevelState_RecordEntityCreated = "#=zw0DWH2yCwj1E";

        // ====================================================================
        // 19. Phase 4 M1 Multi-Faction Mode Symbols
        // ====================================================================
        public static string Method_MapLayers_RebuildEnergyGrid     = "#=zK$nELVArHhqXXa$0lA==";
        public static string Method_MapLayers_InitEnergyConnectivity = "#=z9ok_i231SPp6b3Ux7A==";
        public static string Method_MapLayers_UpdateEnergyCells     = "#=zMxZdonzH58cOsMui6Q==";
        public static string Method_MapLayers_HasPathToAnyCC        = "#=zs1C_pLjYHbdEceIG1y8dYemfTA9s";
        public static string Method_MapLayers_HasPathBetween        = "#=z3gBRVDQqtvENQXOHNg==";
        public static string Field_MapLayers_EnergyGrid             = "#=zVXTH1ahoIxQNg$omKQ==";
        public static string Field_MapLayers_EnergyFrontier         = "#=zwfOTOoiNSnzaMdxGOw==";
        public static string Field_MapLayers_EnergySources          = "#=zzdYbmlOsMh5Qdai_1wg_GcVnp1uyXUY2Jg==";
        public static string Field_MapLayers_EnergyLastIdx          = "#=zI1XwqvydMOklwONBSr1AZauxHESdsKz87A==";
        public static string Field_MapLayers_EnergyInitDone         = "#=z6CNMVnZljsdxmXV9CUnk0EGQyUQH$u7hZA==";
        public static string Field_MapLayers_EnergyLock             = "#=zEj$Wpr4DFANo4O0eAQ==";
        public static string Type_CEnergyTransferer                 = "ZX.Components.CEnergyTransferer";
        public static string Method_CEnergyTransferer_CheckDisconnected = "#=zeJrYi6vVVMO8Q25qqH7ixNY=";
        public static string Method_CEnergyTransferer_UpdateGrid    = "#=zB_XAZFXeOC5f5keLMg==";
        public static string Field_CEnergyTransferer_LastCell       = "#=z95s71LzNbcbs";
        public static string Field_CEnergyTransferer_IsActive       = "#=zT0D_49hLOLfZ2wrX2w==";
        public static string Field_Building_HasEnergyConnection     = "#=zPWtiBZDTAwpyLcsK2w==";
        public static string Method_Building_RefreshEnergy          = "#=zDGe0WvyHfDUGJ1AUiA==";
        public static string Method_LevelSys_IsCellPlayableForEnergy = "#=z9OggxN$iWkcVshXOAQ==";
        public static string Field_ZXLevelState_CachedCC            = "#=zWcIPez8Xawjo";
        public static string Method_ZXLevelState_RefreshCCCell      = "#=z1lX7NrLe$yjs";
        public static string Field_LevelSys_CurrentCC               = "#=zWcIPez8Xawjo";
        public static string Method_CSelectable_SetSelectedInternal = "#=zh0kwu2g=";
        public static string Type_Train                             = "ZX.Commands.Train";
        public static string Type_Upgrade                           = "ZX.Commands.Upgrade";
        public static string Method_ZXCommand_OnFinishProgress      = "#=zThX9FxI=";
        public static string Method_Command_OnComplete              = "#=znpSJWcQ=";
        public static string Method_Command_ExecuteImpl             = "#=zfMM7feQ=";
        public static string Method_ZXEntity_TransferUpgradeState   = "#=z7k$1Q4oQNHe8";
        public static string Type_CNeutralJoinable                  = "ZX.Components.CNeutralJoinable";
        public static string Method_CNeutralJoinable_Update         = "#=z5GPRaBw=";
        public static string Type_CLife                             = "ZX.Components.CLife";
        public static string Method_CLife_Update                    = "#=zzHXxhbjNa0Zf";
        public static string Method_CLife_ApplyDamage               = "#=zXdArBkQ=";
        public static string Method_CLife_ApplyDamage2Arg           = "#=zi4nTn5pLODUq";
        public static string Method_CLife_UpdateSceneObjectParallel = "#=zyeyG75rdugKq";
        public static string Method_CLife_IsShowAllMeters           = "#=z23ABSZqHhVuAmiNUrPkjsp8=";
        public static string Method_CLife_SetShowAllMeters          = "#=zy$2NhjnQFC0acWg6pzXmY4M=";
        public static string Field_CLife_EntityMeter                = "#=zutPmX3AzvFkt";
        public static string Type_OEntityMeter                      = "ZX.GUI.OEntityMeter";
        public static string Field_OEntityMeter_Entity              = "#=zmUYqGIU=";
        public static string Type_ZXDamageType                      = "ZX.ZXDamageType";
        public static string Method_LevelState_RecordEntityDead     = "#=zmGjBHwC$KPGs";
        public static string Field_ZXBehaviour_PickRoamingCell      = "#=zxLay8zPafKGD";
        public static string Field_ZXBehaviour_AttackCCCheck        = "#=zLrn1G$Nq2IYy9z9DhLutuXw=";
        public static string Field_ZXBehaviour_SetInfectedDestiny   = "#=zxSb56aPcvAt3Ruzqaw==";
        public static string Field_ZXBehaviour_SetInfectedDestiny2  = "#=zovJW5KjKdU4o";
        public static string Field_ZXBehaviour_TargetCurrentCC      = "#=zVrYo0VGEG7Sj";
        public static string Method_ZXBehaviour_FindBuildingOrCC    = "#=zTICDnCdrTfea";
        public static string Method_ZXBehaviour_FindEnabledBldgOrCC = "#=zWl4GSKQNpFW2";

        // ====================================================================
        // 20. Phase 4 M2 & M3 Multi-Faction Economy, Tech, Wonders & Visuals
        // ====================================================================
        public static string Field_LevelState_ResourceStorage       = "#=z$AJASl1AiK8t";
        public static string Field_LevelState_FoodSupply            = "#=zVBTXbFQWx5nv";
        public static string Field_LevelState_WorkersSupply         = "#=zEfI2uaoUZ782";
        public static string Field_LevelState_EnergySupply          = "#=zaZY8fVVs7KkTcrzcGA==";
        public static string Field_LevelState_FoodNeeded            = "#=zjc0VGTlxmAwC";
        public static string Field_LevelState_WorkersNeeded         = "#=zT3_qxWviRzqs";
        public static string Field_LevelState_EnergyNeeded          = "#=zFQpg_1MTtOinPniq0A==";
        public static string Field_LevelState_Colonists             = "#=zjHykNU3M_aZ44GcRCw==";
        public static string Field_LevelState_GoldByCC              = "#=zTW_7s8UG6Tbcne31hQ==";
        public static string Field_LevelState_TotalStock            = "#=zotIDJniiBmaD";
        public static string Method_LevelState_Recalculate          = "#=zBpC6By32LAqv";
        public static string Method_LevelState_8hStep               = "#=zgLWBIL0dUIT9ZcCNSQ==";
        public static string Method_LevelState_SetEnhancerBuildings = "#=zxHjqi6_iced29ognGGOgp5TMC9stiUDrhg==";
        public static string Method_LevelState_GetEnhancerBuildings = "#=zDsPVU4dXlejQD9RrXz8QIy8Ssk_1CySn7g==";
        public static string Method_LevelState_AddWoodWithMarket    = "#=zpo2hsxCgQn3I";
        public static string Method_LevelState_AddStoneWithMarket   = "#=zKBFI1SS2BzHt";
        public static string Method_LevelState_AddIronWithMarket    = "#=zynafIZs0wZbU";
        public static string Method_LevelState_AddOilWithMarket     = "#=zOgTGrsIA9_ZE";
        public static string Method_LevelState_AddGoldDirect        = "#=z7dTWXp0=";
        public static string Method_LevelState_AddCost              = "#=zG0slAM4=";
        public static string Method_LevelState_ConsumeCost          = "#=z5YtS5bwlM1kX";
        public static string Method_LevelState_AddOnlyOneExecuted   = "#=zNHCibbkaY4C1bNgYnQ==";
        public static string Method_LevelState_HasOnlyOneExecuted   = "#=zNGgzojiiQIq14QwoDQ==";
        public static string Method_LevelState_GetSellFactorWood    = "#=zTNxqKnSaBBRFMynxNZxc7qI=";
        public static string Method_LevelState_GetSellFactorStone   = "#=zg4iNKCARS_A6O86uYq_VKlKqZ8a_";
        public static string Method_LevelState_GetSellFactorIron    = "#=zLKYHUMak3IMsBXqDgwvXP1w=";
        public static string Method_LevelState_GetSellFactorOil     = "#=zvzbRbTT3bnirsVecV8tTGAo=";
        public static string Method_ZXGame_GetEntityName            = "#=zEM8NoV67DXOL";
        public static string Type_CResourceGenerator                = "ZX.Components.CResourceGenerator";
        public static string Method_CResourceGenerator_Update       = "#=zzHXxhbjNa0Zf";
        public static string Type_PickableItem                      = "ZX.Entities.PickableItem";
        public static string Method_PickableItem_Pick               = "#=zmrUbwuk=";
        public static string Type_Technology                        = "ZX.Commands.Technology";
        public static string Type_UndoBuilding                      = "ZX.Commands.UndoBuilding";
        public static string Type_Destroy                           = "ZX.Commands.Destroy";
        public static string Method_ZXCommand_GetCost               = "#=zcPu1$70ruiRE";
        public static string Method_ZXCommand_NotEnoughResourcesMsg = "#=z7RS7sFWuvt33mk5KNov1rX4=";
        public static string Method_ZXResourcesCost_ForEntityType   = "#=zg0ptF1Dj8iTQ";
        public static string Method_ZXResourcesCost_ForEntity       = "#=zoL958Hc=";
        public static string Method_ZXCommand_CancelRefund          = "#=zTx92yEE=";
        public static string Method_ZXCommand_CancelProgress        = "#=z9whD4sw=";
        public static string Method_ZXMayor_LoadAll                 = "#=zl1IE4Os2suIF";
        public static string Method_ZXCampaign_GetAll               = "#=zUztQ2Xi0BMya";
        public static string Method_ZXCampaign_LoadAll              = "#=zl1IE4Os2suIF";
        public static string Field_ZXEntity_CachedMinimapColor      = "#=zK_R0cmV1aBjs";
        public static string Field_ZXEntity_BaseMinimapColor        = "#=zd_y1feWnG0usZCJzLQ==";
        public static string Field_Building_ResourceCost            = "#=zXbxJzH8=";

        // ====================================================================
        // 21. Phase 4 M4 Multi-Base Map Generator & Multi-Wave Swarms
        // ====================================================================
        public static string Method_LevelEvent_PickGenerators       = "#=zUMCW0sQ=";
        public static string Method_LevelEvent_Trigger              = "#=zrITPs$A=";
        public static string Method_LevelEvent_BuildEntityCounts    = "#=zHI6D76EGh68R";
        public static string Method_LevelEvent_BuildMessage         = "#=z9kNBieQ=";
        public static string Method_LevelEvent_Notify               = "#=zBAspRIo=";
        public static string Type_CUnitGenerator                    = "ZX.Components.CUnitGenerator";
        public static string Method_CUnitGenerator_Update           = "#=zzHXxhbjNa0Zf";
        public static string Method_CUnitGenerator_AddRequest       = "#=zERrxnH$byRKd";
        public static string Field_CUnitGenerator_SpawnBuffer       = "#=zPC3qgqTa864Y";
        public static string Method_GenerationRequest_GetTemplate   = "#=zgkfLCBPOBsM2";
        public static string Method_GenerationRequest_SetTemplate   = "#=zloP7bF56hnHU";
        public static string Type_CInfectionNest                    = "ZX.Components.CInfectionNest";
        public static string Method_CInfectionNest_OnUpdate         = "#=z5GPRaBw=";
        public static string Method_CInfectionNest_GenerateUnits    = "#=zhLBqOyoki5Mmzj47tAxLxu8=";
        public static string Method_CInfectionNest_SpawnToScene     = "#=zt_YNhri1wPuadjceDA==";
        public static string Method_CRotatingEngine_OnUpdate        = "#=z5GPRaBw=";
        public static string Method_CBird_StartFlight               = "#=zxisWwAA=";
        public static string Method_CBird_GetRandomHeight           = "#=z4ZFInv$6iTpo";
        public static string Method_Proyectile_Impact               = "#=zxgVr00U=";
        public static string Method_InfectedHole_GenerateInfected   = "#=zU_6ExxgtTzKNDVbh$g==";
        public static string Method_Locomotive_AddParticleSmoke     = "#=zLy9fAtQPdqXfWKLk$RnIUUk=";
        public static string Method_Dwelling_GetColonistStartPos    = "#=zc79$InrAZEEj6AnLM9kicU8=";
        public static string Type_CMiniMapInfo                      = "ZX.Components.CMiniMapInfo";
        public static string Method_CMiniMapInfo_GetConfig          = "#=zyohOqc5Ng1Am";
        public static string Type_EntityTemplateCatalog             = "#=zYLpZK4K9zSHp";
        public static string NestedType_Catalog_Buildings           = "#=zyx9SpHmg_Pj8YUXUOQ==";
        public static string NestedType_Catalog_Zombies             = "#=zwwyTj9$ODjUy";
        public static string Method_Catalog_DoomNestLarge           = "#=zFvWYnEaYcTiwWWz6pA==";
        public static string Method_Catalog_DoomNestMedium          = "#=zdObI08b0EDdG0TaPCw==";
        public static string Method_Catalog_DoomNestSmall           = "#=zAr9Fw3PhVc7FFNTBvw==";
        public static string Method_Catalog_ZombieGiant             = "#=zq6F4jtPoQUZV263PTQ==";
        public static string Method_Catalog_ZombieMutant            = "#=zETCVfaScp7p0jCA9Ag==";
        public static string Method_Catalog_ZombieStrongA           = "#=zEMa9Cy26vxmi";
        public static string Method_Catalog_ZombieVenom             = "#=zTuDKvlVxpn5uBRPB2A==";
        public static string Method_Catalog_ZombieHarpy             = "#=z_1JbAdKCTe7jAmUh4A==";
        public static string Type_ZombieGiant                       = "ZX.Entities.ZombieGiant";
        public static string Type_ZombieMutant                      = "ZX.Entities.ZombieMutant";
        public static string Type_ZombieStrongA                     = "ZX.Entities.ZombieStrongA";
        public static string Type_ZombieVenom                       = "ZX.Entities.ZombieVenom";
        public static string Type_ZombieHarpy                       = "ZX.Entities.ZombieHarpy";
        public static string Type_ZombieDressedA                    = "ZX.Entities.ZombieDressedA";
        public static string Type_ZombieWeakA                       = "ZX.Entities.ZombieWeakA";
        public static string Type_ZombieWeakB                       = "ZX.Entities.ZombieWeakB";
        public static string Type_ZombieWeakC                       = "ZX.Entities.ZombieWeakC";
        public static string Type_ZombieMediumA                     = "ZX.Entities.ZombieMediumA";
        public static string Type_ZombieMediumB                     = "ZX.Entities.ZombieMediumB";
        public static string Type_ZombieWorkerA                     = "ZX.Entities.ZombieWorkerA";
        public static string Type_ZombieWorkerB                     = "ZX.Entities.ZombieWorkerB";

        // ====================================================================
        // 22. Deterministic Fog-of-War & Watcher Cadence Isolation
        // ====================================================================
        public static string Method_ZXBehaviour_WatchIntervalGate   = "#=z5O$3wVJdMoVTAfFU1A==";
        public static string Type_CMapWatcher                       = "ZX.Components.CMapWatcher";
        public static string Field_CMapWatcher_WatchRange           = "#=z5A00j9MXV3op";
        public static string Type_CInvisibleWhenNotWatched          = "ZX.Components.CInvisibleWhenNotWatched";
        public static string Method_CInvisibleWhenNotWatched_UpdateOpacity = "#=zeSvSmIE=";
        public static string Method_CInvisibleWhenNotWatched_OnUpdate      = "#=zzHXxhbjNa0Zf";
        public static string Field_MapLayers_FogEnabled             = "#=zAWAnTYtmVWSWf5QWuplIscs=";
        public static string Method_MapLayers_RevealCellRadius      = "#=z$YIzGtguLyaT";
        public static string Method_MapLayers_IsExploredPoint       = "#=zm1sFXg4ILBZxoivUvA==";
        public static string Method_MapLayers_IsWatchedPoint        = "#=z4SfTR0oOSoLp";
        public static string Method_MapLayers_IsNearExplored        = "#=zdnaioeiQZgd6TvCsa2ua8_w=";

        // ====================================================================
        // 23. Multi-Faction Economy/Energy/UI & Pickable Isolation Fixes
        // ====================================================================
        public static string Type_SystemForBuildings                = "ZX.Entities.SystemForBuildings";
        public static string Method_SystemForBuildings_RefreshEnergyDisable = "#=zODytuS1LHM4E_N3DvA==";
        public static string Method_ZXComponent_OnEnabledChanged    = "#=zIk2EaEJTf3c6";
        public static string Field_PickableItem_AlreadyPicked       = "#=zoaEq1wU=";
        public static string Field_LevelSys_IsLoadingSave           = "#=zRaAr7bjjJYff";
        public static string Method_LevelSys_UpdateArmyUnitPortraits = "#=zrzf6zLNtxR3U";
        public static string Field_LevelSys_ArmyUnitSlots           = "#=z$WhvGGGoeVGLk_jSOA==";
        public static string Type_HumanArmyUnit                     = "ZX.Entities.HumanArmyUnit";
        public static string Method_ZXEntity_GetPortraitImage       = "#=z4rAEZvL3sXcas_ze0A==";
        public static string Type_CInfected                         = "ZX.Components.CInfected";
        public static string Method_CInfected_ApplyInfection        = "#=zwFrxy9J7y13r";
        public static string Method_CCommandable_ClearQueue         = "#=z3P7$1GylMKheq8krbEnTC$I=";
        public static string Type_Repair                            = "ZX.Commands.Repair";
        public static string Method_CCommandable_BuildAvailableCmds = "#=zRhI5xDfzIk02";
        public static string Field_CCommandable_StaticCmdCache      = "#=zLGijJIRgCor_hMppCw==";
        public static string Method_SystemBuilder_NotifyEntityComplete   = "#=zIwycfxEZxdY3";
        public static string Method_SystemBuilder_NotifyResearchComplete = "#=zalinkamoakzVjdmD2zQ3iqw=";

        // ====================================================================
        // 24. Stage 5 Zombie Dormancy & Tiered Simulation LOD Symbols
        // ====================================================================
        public static string Field_CLife_CurrentLife                = "#=zhHfykfs=";
        public static string Field_CLife_PendingDelta               = "#=zVVJ6r$Bt0NyK";
        public static string Field_BData_OwnerEntity                = "#=zIuCqHApzmkOGXXyxMg==";
        public static string Field_CMovable_TargetPosition          = "#=zx1L3mWRqDcT7";
        public static string Method_ZXEntity_GetWatcher             = "#=zFSiAQxYFx7B9";

        // ====================================================================
        // 25. Custom Level & Steam Workshop Serialization Symbols
        // ====================================================================
        public static string Type_ZXFileInfo                        = "ZX.ZXFileInfo";
        public static string Type_ZXModFile                         = "ZX.ZXModFile";
        public static string Type_ZXModFileCustomLevel              = "ZX.ZXModFileCustomLevel";
        public static string Method_ZXFileInfo_Read                 = "#=z0D4mh0Q=";
        public static string Method_ZXFile_Read                     = "#=zyuVTytDlXbMA";
        public static string Method_ZXFile_Write                    = "#=zxjEnyeUCASiC";

        // ====================================================================
        // 26. Co-op Extended Tech Tree (Mobility & AoE Balance) Symbols
        // ====================================================================
        public static string Method_ZXGame_InitCommands             = "#=zCr_j9C0uHkPXZ$SDGA==";
        public static string Field_ZXGame_Language                  = "#=zCw_OUtk=";
        public static string Method_ZXCommand_LoadParams            = "#=zS4$$Lew=";
        public static string Method_ZXCommand_SetDefaultParams      = "#=znVNnwuDpcyTs";
        public static string Method_ZXCommand_RefreshCostCache      = "#=zAUa9rQAiY6ek";
        public static string Method_ZXCommand_CheckPerTickProd      = "#=z$HW1u2avGI2so0TLg6a61YZoudmtV6$W8A==";
        public static string Method_ZXCommand_PerformEffect         = "#=zPZOGjUTtkdy$";
        public static string Method_ZXCommand_GetProgressText       = "#=zr9E0Y2oTuyd6";
        public static string Method_CMovable_ComputeSpeed           = "#=zRwhr6_cVbBr_";
        public static string Method_Train_ReserveUpkeep             = "#=zEjiaQKLJuj2V5aXjiw==";
        public static string Method_Train_ReleaseUpkeep             = "#=z6YYk1ExkWvhWXnV3NQ==";
        public static string Type_SoldiersCenter                    = "ZX.Entities.SoldiersCenter";
        public static string Type_AdvancedUnitCenter                = "ZX.Entities.AdvancedUnitCenter";
        public static string Type_ShockingTower                     = "ZX.Entities.ShockingTower";
        public static string Type_EnergyWoodTower                   = "ZX.Entities.EnergyWoodTower";
        public static string Type_OilPlatform                       = "ZX.Entities.OilPlatform";
        public static string Type_TechShockingTower                 = "ZX.Commands.TechShockingTower";
        public static string Type_ZXCommandDefaultParams            = "ZX.ZXCommandDefaultParams";
        public static string Type_ZXHelp                            = "ZX.ZXHelp";
        public static string Field_LevelState_NeedsRecalculate      = "#=zQ8Gu1cgXAhdCN50qDUS4pPs=";

        // ====================================================================
        // 27. Multi-Faction Ally Alert & Minimap Attack Blink Isolation Symbols
        // ====================================================================
        public static string Method_SystemBuilder_NotifyBuildingInfected = "#=ziiODx_M3bm97Bse4SqqCgtk=";
        public static string Method_SystemBuilder_NotifyEntityAttacked   = "#=z_PDaw3cTen1Lsoo_nzm7pDY=";
        public static string Method_MapLayers_PaintEntityMinimap         = "#=zXqbpuf9S1A5cQnVYkw==";

        // ====================================================================
        // 28. Late-Game Swarm Algorithmic Optimization Suite Symbols
        // ====================================================================
        public static string Method_CMovable_OnUpdate              = "#=z5GPRaBw=";
        public static string Method_CMovable_StartUpdatePhysics    = "#=zkgQp3Dx6LolarfpKKQ==";
        public static string Method_CMovable_StepAngle             = "#=zblmGgms=";
        public static string Method_CMovable_CheckDiagCorner       = "#=zM8al9CwXAM4TaDpw1TK1AdM=";
        public static string Method_CMovable_GetCellPoint          = "#=zVALZ9bCi6h85Kp1szZamE90W5uMB";
        public static string Field_CMovable_CellFootprintSize      = "#=zaEz384L8BdkBD$9eFb9jRg5sK8kR";
        public static string Field_CMovable_BellFactor             = "#=z0l82Y9z76YJp58yPhQ==";
        public static string Field_CMovable_MovementMode           = "#=zU8xHzv02Eue_";
        public static string Field_CMovable_AppliedMass            = "#=zCIld_kk3JcE4";
        public static string Field_CMovable_BaseMass               = "#=zo2wBzZSSu51E";
        public static string Field_CMovable_PopWaypointNextTick    = "#=zJ0kHkkj$70dP";
        public static string Field_CMovable_Enable                 = "#=zQ$OQTSfnT4lprc$8cA==";
        public static string Field_CMovable_FastCornerGuard        = "#=zFtMxRPtWf$LkcEUZoXeeFAFOpiuVWwz2cg==";
        public static string Field_CMovable_CurrentSpeed           = "#=zLnAE$gO8EOG2";
        public static string Method_ZXEntity_GetSprite             = "#=zbkLIvkCtqwewx0xa2A==";
        public static string Method_CSprite_CheckPulled            = "#=zykGuoNdyOv10tsMpy8FzNkE=";
        public static string Field_CSprite_CurrentAnim             = "#=za7pUzvqbWjrs";
        public static string Field_CSprite_AnimProgress            = "#=zbBN4HvXVWuDv";
        public static string Method_SpriteAnim_GetProgress         = "#=z_y5dBgkM5Q4t";
        public static string Method_ZXEntity_CanAttackTarget       = "#=z6Pe6bZHEJG5Tmx0fr$IrClU=";
        public static string Method_CUnitGenerator_OnUpdate        = "#=zzHXxhbjNa0Zf";
        public static string Method_ZXLevelEvent_Trigger           = "#=zrITPs$A=";

        // ====================================================================
        // 30. Stage C Save/Load Precision & Target Normalization Symbols
        // ====================================================================
        public static string Field_CEntityWatcher_TargetId         = "#=zCpjgds6$9kwn7WRKPA==";
        public static string Field_BData_ActionTarget              = "#=zr3x0gSk=";
        public static string Field_ZXCommandTarget_EntityRef       = "#=zoTI4VMw72das";
        public static string Type_CBehaviour                       = "ZX.Components.CBehaviour";

        // ====================================================================
        // 31. Campaign Hub (Out-of-Match Co-op Sync) Symbols
        // ====================================================================
        public static string Method_ZXGame_ExitLevelToCampaign     = "#=zWCmcrOU$UwwfhacozAUiVe4=";
        public static string Method_ZXGame_PlayTextClip            = "#=zhyCmpRZNmz$V";
        public static string Method_ZXGame_PlayVideo               = "#=zz0__FlAzbM3R";
        public static string Method_ZXGame_ShowCampaignCompleted   = "#=zfDoraNu0LFb0Cd7QlA==";
        public static string Method_CampaignSys_OnLoadComplete     = "#=zwK_pUIeRBpbp";
        public static string Method_CampaignSys_SetSection         = "#=zug9WEZ0=";
        public static string Method_CampaignSys_OpenGameMenu       = "#=zzka5dmAa0T2CCA26KA==";
        public static string Method_CampaignSys_ShowDifficultyDlg  = "#=zMYsgGCY9iI9bnN_1ad1oOh8=";
        public static string Method_CampaignSys_ShowHeroChooseDlg  = "#=zlnQbbnm$HxM73HSRvA==";
        public static string Method_CampaignSys_ShowNewsDlg        = "#=ziWiYQi_Ld0zlevvbMg==";
        public static string Method_CampaignSys_ShowMissionEndStats= "#=zMdyC1ahrx_F65kJeiw==";
        public static string Method_CampaignSys_ShowMissionInLevelDlg = "#=zO4QkFWFqNm3TGuqW8Q==";
        public static string Method_CampaignSys_ShowCampaignScoreDlg = "#=zlG1hf0OPENFtY45qOXYx4vE=";
        public static string Method_CampaignSys_RefreshResearchTree = "#=zrP3F5pMF_YpL4hPZKg==";
        public static string Method_CampaignSys_RefreshHeroPanel   = "#=zk2iwrrO60$QX";
        public static string Method_CampaignSys_RefreshHeroPerks   = "#=zOdOGS0vo1owb";
        public static string Method_CampaignSys_OnMissionClicked   = "#=zHsnYfYJ9R8QCAE2ITnw5mOw=";
        public static string Method_CampaignSys_PanToWorldPoint    = "#=zla68d1FtXCduq1gg7A==";
        public static string Method_CampaignSys_OpenMissionWindow  = "#=zTXVeLEzmp9Q3Xxvsig==";
        public static string Method_CampaignSys_InitWorldMap       = "#=zFpgaOrgqHAzLKPVeVw==";
        public static string Field_CampaignSys_CurrentSection      = "#=zJp_imGTmE$cF";
        public static string Field_CampaignSys_InputEnabled        = "#=zghU0SVAik$L3";
        public static string Field_CampaignSys_WorldMapObj         = "#=zT2kHpnxKPvIZ92A_gQ==";
        public static string Field_CampaignSys_WorldMapZoom        = "#=zKstKiewOGH7l";
        public static string Field_CampaignSys_TechTreeCtrl        = "#=zTdXX7Etql1TL$hvW54ITWik=";
        public static string Field_CampaignSys_HeroPanelObj        = "#=ziyw4D40RFK_U168V4g==";
        public static string Field_CampaignSys_RootHudObj          = "#=zphg$7T0x0GWi";
        public static string Field_CampaignSys_MissionObjList      = "#=z0ARgUleZVh4a4n2jfw==";
        public static string Field_CampaignSys_HudStripObj         = "#=z7aj6HTwPjz9p";
        public static string Method_CampaignState_UnlockRefresh    = "#=zi1WCBXHHZbDP9kyaFQ==";
        public static string Method_CampaignState_EntitiesRefresh  = "#=zn_hO_SVAE4k8";
        public static string Method_CampaignState_BuyResearch      = "#=zYQOmNDl3GrLXjDZeOA==";
        public static string Method_CampaignState_RefundResearch   = "#=zbkVHqZ9cKv04ViPqdDFWadE=";
        public static string Method_CampaignState_BuyHeroPerk      = "#=znl8geUq8H$xB";
        public static string Method_CampaignState_RefundHeroPerk   = "#=zwrsw9ZH2_NKyfHF$cQ==";
        public static string Method_CampaignState_SetLastMission   = "#=zKCoKYUasWZjk3rBl0nkgrU3hMML5";
        public static string Field_CustomCommandCategory_Current   = "#=zQFWYIvs=";

        // ====================================================================
        // 32. Universal Custom Level Scripts, Popups & Author SDK Symbols
        // ====================================================================
        public static string Method_ZXGame_GetCustomLevelString      = "#=zocz6W6JZ1GcB";
        public static string Field_ZXGame_LastCustomStringsFile      = "#=zSnj5KSQqqJuTlIezQQ==";
        public static string Method_LevelSys_ProcessLevelEvents      = "#=zYLKxXgACiNx8";
        public static string Method_MsgBox_AskForOption              = "#=zClgjGPK5QiQu";
        public static string Method_MsgBox_ShowWindowMsg             = "#=zhWLC3K8=";
        public static string Method_MsgBox_GiveResources             = "#=zEzHDQrd18Wje";
        public static string Method_MsgBox_GiveBonusEntities         = "#=zsniPXnW6YfJ9XsBSaQ==";
        public static string Method_MsgBox_GiveBonusTechs            = "#=zR5C0hjM_jdnS2ki7w4E_kriDNZtn";
        public static string Method_ZXWindow_Hide                    = "#=zePbLN$s=";
        public static string Method_ZXWindow_Show                    = "#=zyruJg$0=";
        public static string Method_ZXScript_Execute                 = "#=zfmgzkuw=";
        public static string Field_ZXScript_Current                  = "#=zQFWYIvs=";
        public static string Method_ZXAction_Execute                 = "#=zfmgzkuw=";
        public static string Method_ZXAction_OnExecute               = "#=zfMM7feQ=";
        public static string Method_ZXAction_ToOptionString          = "#=zpMICrbDDifrq";
        public static string Method_ZXAction_GetParentData           = "#=zu8wr$Mg=";
        public static string Method_ZXCompiler_ExecuteCode           = "#=z5rGFcls=";
        public static string Method_ZXCompiler_EvaluateCondition     = "#=zSS$rH0MZbZWv";
        public static string Method_ZXCompiler_ProcessText           = "#=zFWurNQs=";
        public static string Method_ResourcesPack_AddToColony        = "#=zm6khxjKKe8jNioM4Lw==";
        public static string Method_EntityBonusPack_AddToColony      = "#=zm6khxjKKe8jNioM4Lw==";

        /// <summary>
        /// Switches symbol bindings at startup when running inside JKstring's TABModLoader
        /// deobfuscated TheyAreBillions.exe runtime. No-op on vanilla Steam executable.
        /// </summary>
        public static void ApplyRuntimeProfile(bool isModLoader)
        {
            ApplyRuntimeProfile(isModLoader, usesRewrittenEnergySystem: true);
        }

        public static void ApplyRuntimeProfile(bool isModLoader, bool usesRewrittenEnergySystem)
        {
            if (!isModLoader || IsModLoaderProfileApplied)
                return;
            IsModLoaderProfileApplied = true;

            // 1. Top-Level Core Systems
            Type_ZXGame                    = "ZX.ZXGame";
            Type_ZXSystem                  = "ZX.ZXSystem";
            Type_ZXSystemGameLevel         = "ZX.ZXSystem_GameLevel";
            Type_ZXSystemMainMenu          = "ZX.ZXSystem_StartScreen";
            Type_ZXSystemCampaign          = "ZX.ZXSystem_CampaignDashboard";
            Type_ZXSystemMapLayers         = "ZX.Systems.SysMiniMapUpdater";
            Field_MapLayers_Current        = "Current";
            Field_MapLayers_VisibleCells   = "LayerShadow";
            Field_MapLayers_VisibleBackBuf = "_CurrentLayerShadow";
            Field_MapLayers_ExploredCells  = "LayerFog";
            Type_ZXSystemAudio             = "ZX.Systems.SysSoundSystem";
            Type_ZXSystemBuilder           = "ZX.Systems.SysEventManager";
            Type_ZXSteamManager            = "#=za9v98gDkbzorW3jzcw==";
            Type_ZXMessageBoxHelper        = "ZX.GUI.ZXMessageBox";
            Type_ZXFontCatalog             = "ZX.TextTemplates";

            // 2. Universal Singleton Getter Name
            Method_GetCurrentSingleton     = "get_Current";

            // 3. ZXGame Members
            Field_ZXGame_AllCommandsList       = "Commands";
            Method_ZXGame_Localize             = "W";
            Method_ZXGame_GetSavesDirectory    = "get_SaveGameFolder";
            Method_ZXGame_WriteSaveFile        = "WriteSaveGameFile";
            Method_ZXGame_ReadSaveFile         = "ReadSaveGameFile";
            Method_ZXGame_SaveGameFlow         = "SaveGame";
            Method_ZXGame_LoadGameAndEnter     = "LoadGameSaved";
            Method_ZXGame_IsSaveLoadable       = "CheckSaveGame";
            Method_ZXGame_ShowMayorSelection   = "ShowChooseMajorWindow";
            Method_ZXGame_ShowSelectedMayors   = "ShowMayorsWindow";
            Method_ZXGame_ReturnToMainMenu     = "ShowStartScreen";
            Field_ZXGame_LoadingFadeObj        = "_OFade";
            Method_ZXGame_IsMultiplayer        = "get_IsMultiplayer";
            Method_ZXGame_SetPlayerMode        = "set_PlayerMode";
            Field_ZXGame_StartupFadeActive     = "ChangingScene";
            Field_ZXGame_LoadingSaveGame       = "LoadingSaveGame";
            Field_ZXGame_WaitCursorCount       = "_NWaitCursorRequests";
            Method_ZXGame_EndWaitCursor        = "HideWaitCursor";

            // 4. ZXSystemMainMenu (ZXSystem_StartScreen) Members
            Field_MainMenu_GridLayout          = "_OMainGameMenu";
            Field_MainMenu_CategoryButtonsDict = "_MenuCategories";
            Field_MainMenu_ReadyForInput       = "_MenuEnabled";
            Field_MainMenu_ContinueButton      = "_ButtonContinue";
            Method_MainMenu_SwitchCategory     = "UpdateMenu";
            Method_MainMenu_OnLoadComplete     = "ShowScene";
            Method_MainMenu_OnContinueLoad     = "bContinue_Activated";
            Method_MainMenu_OnNewCampaign    = "BCampaign_Activated";
            Method_MainMenu_OnNewSurvival      = "bNewSurvivalGame_Activated";
            Method_MainMenu_OnCustomMap        = "_BCustomLevels_Activated";

            // 5. ZXSystemGameLevel Members
            Field_LevelSys_OWorld                  = "_OWorld";
            Field_LevelSys_PendingCommand          = "_CurrentCommand";
            Field_LevelSys_PendingTarget           = "_CurrentTarget";
            Field_LevelSys_MouseWorldPos           = "_MouseWorldPosition";
            Field_LevelSys_MouseWorldCell          = "_MouseCell";
            Field_LevelSys_MouseEntity             = "_MouseEntity";
            Field_LevelSys_BuildAreaCursor         = "_OCellAreaCursor";
            Field_LevelSys_CommandsManager         = "_CommandsControl";
            Field_LevelSys_SelectionManager        = "_SelectionControl";
            Field_LevelSys_PauseButton             = "_OButtonPlay";
            Field_LevelSys_MiniMap                 = "_OMiniMap";
            Field_LevelSys_CameraIntroAnim         = "_ShowNewGameAnimation";
            Field_LevelSys_HudRoot                 = "_OGUI";
            Field_LevelSys_IntroStartTime          = "_NewGameAnimationStartTime";
            Method_LevelSys_SetCameraArea          = "SetCameraArea";
            Method_LevelSys_InitLevel              = "LoadLevel";
            Method_LevelSys_OnLevelLoadComplete    = "ShowScene";
            Method_LevelSys_ShowWonderCompleted    = "ShowWonderWindow";
            Method_LevelSys_OnSceneRightClick      = "_OWorld_MouseRightDown";
            Method_LevelSys_OnSceneLeftClick       = "_OWorld_MouseLeftDown";
            Method_LevelSys_ExecutePendingCmd      = "OnSelectedTargetForCurrentCommand";
            Method_LevelSys_GroupMoveSelected      = "SetDistributedPositionTargetToSelectedUnits";
            Method_LevelSys_AssignGroupMove        = "SetDistributedPositionTargetToUnits";
            Method_LevelSys_ShowGroundIndicator    = "ShowTravelTargetAnimation";
            Method_LevelSys_OpenGameMenu           = "ShowGameMenu";
            Method_LevelSys_ShowTopBanner          = "ShowMessage";
            Method_LevelSys_EnqueueNotification    = "ShowEventMessage";
            Method_LevelSys_RefreshCmdPanel        = "UpdateCommands";
            Method_LevelSys_MarkSelectionChanged   = "UpdateSelection";
            Method_LevelSys_RefreshSelectionGroupsHud = "CheckSelectionGroups";
            Method_LevelSys_ClearPendingBuildMode  = "CancelSelectingTarget";
            Method_LevelSys_TriggerGameEnd         = "EndGame";
            Method_LevelSys_ShowSurvivalEnd        = "EndGameSurvival";
            Method_LevelSys_ShowCampaignEnd        = "EndGameCampaign";
            Field_LevelSys_GameEndedFlag           = "EndingGame";

            // 6. ZXCommand & Build & Train & Mayor
            Method_ZXCommand_GetById           = "FromID";
            Method_ZXCommand_GetByName         = "FromName";
            Method_ZXCommand_GetGeneric        = "Get";
            Method_ZXCommand_Execute           = "Execute";
            Method_ZXCommand_CanExecute        = "IsEnabledFor";
            Method_ZXCommand_IsVisible         = "IsVisibleFor";
            Method_ZXCommand_GetResourcesCost  = "GetResourcesCost";
            Method_ZXCommand_CancelExecution   = "Cancel";
            Method_ZXCommand_GetTitle          = "GetName";
            Method_ZXCommand_GetDescription    = "GetDescription";
            Method_ZXCommand_GetIcon           = "GetImageFor";
            Method_ZXCommand_GetHelp           = "GetHelpFor";
            Field_ZXCommand_ErrorMsg           = "MessageReasonNotEnabled";
            Method_ZXCommand_MaxInstancesMsg   = "get_MessageNotEnabled_MaxInstances";
            Method_ZXCommand_MinColonistsMsg   = "get_MessageNotEnabled_MinColonists";
            Method_ZXCommand_OnEnqueue         = "OnEnqueue";
            Method_ZXCommand_OnDequeue         = "OnDequeue";
            Method_TheInn_GetMercenaries       = "get_MercenariesAvailable";
            Method_Build_PlaceBuilding         = "PerformBuild";
            Method_BuildOrTrain_GetForType     = "For";
            Field_ZXMayor_Registry             = "All";
            Method_ZXMayor_Apply               = "ActivateOnLevelState";
            Method_ZXMayor_GetColonistsPerLevel = "GetNColonistPerLevel";

            // 7. ZXEntity & Components
            Method_ZXEntity_GetCommandable         = "get_CCommandable";
            Method_ZXEntity_GetSelectable          = "get_CSelectable";
            Method_ZXEntity_Unselect               = "UpdateCategoryMask";
            Method_ZXEntity_SpawnInfectedUnits     = "RaiseZombies";
            Method_ZXEntity_DetectCellWithActivity = "DetectCellWithActivity";
            Method_ZXEntity_IsOppositeNature       = "IsEnemy";
            Method_CUnitsHolder_LayoutUnits        = "DistributeUnits";
            Method_LevelState_SpawnOverflowPickable = "AddPickableItemToCommandCenter";
            Method_ZXCommand_ApplyDamageToTarget   = "PerformAttackEffectOnTarget";
            Method_ZXCommand_GetTargetsInAttackArea = "GetEntitiesInEffectAreaFromActor";
            Method_ZXEntity_GetLife                = "get_CLife";
            Method_ZXEntity_GetMovable             = "get_CMovable";
            Method_ZXEntity_GetDefaultParams       = "get_Params";
            Method_ZXEntity_RefreshBodyMask        = "UpdateCategoryMask";
            Method_Zombie_OnAttacked               = "OnAttackedBy";
            Method_CEntityWatcher_UpdateWatch      = "UpdateNearestEnemy";
            Method_CEntityWatcher_GetWallInRoute   = "GetWallInRoute";
            Method_CEntityWatcher_AlertOnAttack    = "UpdateByBeingAttacked";
            Field_CEntityWatcher_TargetMask        = "_EnemyMask";
            Field_CEntityWatcher_TargetEntity      = "_NearestEntityEnemy";

            Method_CCommandable_GetCurrentCmd      = "get_Command";
            Method_CCommandable_SetCurrentCmd      = "set_Command";
            Method_CCommandable_EnqueueOrder       = "EnqueueCommand";
            Method_CCommandable_CancelQueueAt      = "CancelCommandQueued";
            Method_CCommandable_CancelCurrent      = "CancelCurrentCommand";
            Method_CCommandable_AdvanceQueue       = "SetDefaultCommand";
            Field_CCommandable_Command             = "_Command";
            Field_CCommandable_Target              = "_Target";
            Field_CCommandable_ShouldUpdateCmd     = "_ShouldUpdateCommand";

            Field_CSelectable_SelectedList         = "AllSelected";
            Method_CSelectable_GetPrimary          = "get_CurrentEntitySelected";
            Method_CSelectable_UnselectAll         = "UnSelectAll";
            Method_CSelectable_UpdateIluminator    = "UpdateIluminator";

            Field_CMovable_PendingPathRequest      = "_PathFindingRequest";
            Field_CMovable_PathList                = "_Path";
            Field_CMovable_PendingPathResult       = "_NewPathFound";
            Field_CMovable_LastEvaluatedTarget     = "_LastDestinyProcessed";
            Field_CMovable_DirectPathFlag          = "_IsTargetReachable";
            Field_CMovable_StuckTimestamp5s        = "_TimeLastPosition5s";
            Field_CMovable_StuckTimestamp2s        = "_TimeLastPosition2s";
            Field_CMovable_StuckTimestamp1s        = "_TimeLastPosition1s";
            Field_CMovable_StuckPos5s              = "_NextLastPosition5s";
            Field_CMovable_StuckPos2s              = "_NextLastPosition2s";
            Field_CMovable_StuckPos1s              = "_NextLastPosition1s";
            Field_CMovable_StopMassA               = "_MassStopped";
            Field_CMovable_StopMassB               = "_MassFiring";
            Method_CMovable_FindPath               = "FindPath";
            Method_CMovable_CheckJumping           = "CheckJumping";
            Method_CMovable_MoveTo                 = "MoveTo";
            Method_CMovable_GetNextCell            = "get_NextCell";
            Method_CMovable_Stop                   = "Stop";

            Method_CBehaviour_GetPerformFullReset  = "get_PerformFullReset";
            Method_CBehaviour_SetPerformFullReset  = "set_PerformFullReset";
            Method_CBehaviour_SetPerformResetMem   = "set_PerformResetMemNodes";
            Method_CBehaviour_OnUpdate             = "OnUpdate";

            // 8. ZXLevelState Members
            Method_ZXLevelState_SaveTimeState      = "ReadCurrentGameState";
            Method_ZXLevelState_RestoreTime        = "WriteCurrentGameState";
            Method_ZXLevelState_ConsumeRes         = "PayResources";
            Method_ZXLevelState_RefundRes          = "AddResources";
            Method_ZXLevelState_CanAffordRes       = "CanPayResources";
            Method_ZXLevelState_AvailFood          = "get_RemainingFood";
            Method_ZXLevelState_AvailWorkers       = "get_RemainingWorkers";
            Method_ZXLevelState_AvailEnergy        = "get_RemainingEnergy";
            Method_ZXLevelState_GetDXLevel         = "get_CurrentLevel";
            Method_ZXLevelState_ConsumeBonus       = "RemoveBonusEntity";
            Method_ZXLevelState_GetBonusCount      = "GetBonusEntityCount";
            Method_ZXLevelState_GetSelectionGroups = "get_EntitySelectionGroups";
            Method_ZXLevelState_RecalcResources    = "OnStartFrame";
            Field_LevelState_Wood                  = "_Wood";
            Field_LevelState_Stone                 = "_Stone";
            Field_LevelState_Iron                  = "_Iron";
            Field_LevelState_Oil                   = "_Oil";
            Field_LevelState_Gold                  = "_Gold";
            Method_LevelState_GetEnableRecalc      = "get_EnableUpdateResourceStats";
            Method_LevelState_SetEnableRecalc      = "set_EnableUpdateResourceStats";

            // 9. GUI & MessageBox Helpers
            Method_MsgBox_ShowAlert            = "ShowOK";
            Method_MsgBox_ShowOkCancel         = "AskOKCancel";
            Method_MsgBox_ShowYesNo            = "AskYesNo";
            Method_MsgBox_ShowInputBox         = "AskForText";
            Method_MsgBox_ShowListSelector     = "AskForOptionAndCancel";
            Method_MsgBox_GetPlainTextRenderer = "get_TemplateTextMedium";
            Method_ZXWindow_AddBottomButton    = "AddButton";
            Method_ZXWindow_ShowWindow         = "Show";
            Method_ZXWindow_CloseWindow        = "Hide";
            Type_ZXFontCatalogFonts            = "ZX.TextTemplates+Interface";
            Method_Font_Heading                = "get_TitleSmall";
            Method_Font_Secondary              = "get_NormalGreen";
            Method_Font_Body                   = "get_Normal";
            Method_Font_Plain                  = "get_NormalBig";
            Method_OMiniMap_PingCell           = "ShowEvent";
            Method_SteamMgr_RunCallbacks       = "#=zaHxRWYef2mrY";
            Field_ZXButtonSteam_Label          = "_OText";
            Type_VisualEffects                 = "ZX.VisualEffects";

            // 10. SysSoundSystem
            Field_Audio_Current                = "Current";
            Method_Audio_PickFromList          = "GetNextSoundIndex";
            Method_Audio_PickWeightedVoice     = "PlayUnitVoiceSoft";
            Method_Audio_StartAmbient          = "PlayBuildingSound";
            Method_Audio_PlayUnique            = "PlayUniqueSound";
            Method_Audio_PlayEntitySound       = "PlaySoundAtEntity";
            Method_Audio_PlayPosSound          = "PlaySoundAtPosition";
            Method_Audio_PlayPosSound3D        = "PlaySoundAtPositionSoft";
            Method_Audio_Play2DSound           = "PlaySound";
            Method_Audio_PlayNamed2DSound      = "PlayRandomSound";
            Method_Audio_PlayNotification      = "PlayNotification";

            // 11. SysColonists
            Field_SysColonists_Cursor          = "_NWorkingBuilding";
            Field_SysColonists_List            = "_WorkingBuildings";
            Method_SysColonists_GetCurrent     = "get_Current";
            Method_SysColonists_RebuildList    = "UpdateWorkingBuildings";

            // 12. Terrain & Behaviour
            Type_TerrainSystem                 = "ZX.Systems.SysTerrainResources";
            Method_TerrainSystem_GetCurrent    = "get_Current";
            Field_ZXBehaviour_PickFarmCell     = "ColonistGetRandomFarmPosition";
            Method_BData_GetOwner              = "get_This";
            Method_ZXEntity_GetParams          = "get_Params";

            // 13. Zombie & Entity Placement
            Method_ZXEntity_GetBehaviour       = "get_CBehaviour";
            Field_BData_TargetRef              = "TargetEntityRef";
            Method_ZXEntity_CanPlaceAtCell     = "CanBePlacedAtSubCell";
            Method_ZXEntity_CanPlaceAtCenter   = "CanBeBuiltAtCell";
            Field_ZXEntity_PlaceErrorMsg       = "MessageForCannotBuildInCurrentCell";
            Method_ZXEntity_UpdateCellPosition = "SetParams";

            // 14. Mayor Choosing State
            Method_ZXLevelState_IsChoosingMayor  = "get_ChoosingMayor";
            Method_ZXLevelState_SetChoosingMayor = "set_ChoosingMayor";

            // 15. Map Generator & Transitions
            Type_MapGenerator                  = "ZX.GameSystems.ZXLevelGenerator";
            Method_MapGenerator_Generate       = "Create";
            Method_ZXMapTheme_GetThemes        = "get_AllThemes";
            Method_ZXMapDrawer_Apply           = "UpdateLevel";
            Method_ZXMapDrawer_GetTheme        = "get_Theme";
            Field_ZXGameConfig_GrassQuality    = "_GrassQuality";
            Method_ZXLevelEvent_ScalePopulation = "ScaleUnitsCount";
            Method_ZXLevelEvent_Create         = "Create";
            Method_ZXLevelEvent_ScaleTime      = "ScaleTime";
            Method_LevelSys_CapturePanorama    = "RenderColonyScreenshot";
            Method_LevelSys_EnterGameView      = "ShowScene";
            Method_ZXGameState_SetCurrent      = "set_Current";
            Method_ZXLevelState_SetCurrent     = "set_Current";
            Method_ZXLevelState_PreInit        = "WriteCurrentGameState";
            Method_ZXGame_ResetWorldState      = "Clear";
            Method_ZXGame_AsyncTransition      = "ChangeScene";
            Type_ProgressWindowHelper          = "ZX.GUI.ZXMessageBox";
            Field_ProgressWindow_Current       = "CurrentWindowTask";
            Field_LevelSys_IntroCinematic      = "_ShowNewGameAnimation";
            Field_LevelSys_ScreenAnim          = "_FullSceneAnimation";

            // 16. Keyboard Bindings Manager
            Type_KeyboardBindingsManager       = "ZX.ZXKeyboardManager";
            Method_Keyboard_IsKeyForCommand    = "IsKeyFor";

            // 17. Phase 1 Async-Align
            Method_Building_SpawnColonists     = "CreateColonist";
            Field_Building_EnhancerCacheIter   = "_UnderEnhancerBuildingIterationUpdated";
            Field_OCellAreaCursor_LastEnergyCell = "_LastCellWithEnergyTransfer";
            Method_OCellAreaCursor_ClearEnergyPreview = "RemoveEnergyTransferRadius";
            Method_OCellAreaCursor_UpdateVisual = "UpdateEntity";

            // 18. Phase 2 & 3 Async Delta
            Method_Building_RecalcResources    = "UpdateResources";
            Method_Structure_UpdateEnabled     = "CheckIfIsEnabled";
            Method_LevelState_RecordEntityCreated = "OnEntityCreated";

            // 19. Phase 4 M1 Multi-Faction Mode
            Method_MapLayers_RebuildEnergyGrid     = "UpdateEntitiesEnergy";
            Method_MapLayers_InitEnergyConnectivity = "UpdateEntitiesEnergy";
            Method_MapLayers_UpdateEnergyCells     = "UpdateEntityEnergy";
            Method_MapLayers_HasPathToAnyCC        = "IsEnergyConnectedToCommandCenterAtCell";
            Method_MapLayers_HasPathBetween        = "IsEnergyConnectedFrom";
            Field_MapLayers_EnergyGrid             = "LayerEnergy";
            Field_MapLayers_EnergyFrontier         = "_ConnectedSupplyCells";
            Field_MapLayers_EnergySources          = "_ReachSeeds";
            Field_MapLayers_EnergyLastIdx          = "_ReachVersion";
            Field_MapLayers_EnergyInitDone         = "_ReachBuilt";
            Field_MapLayers_EnergyLock             = "_LockEnergy";
            Method_CEnergyTransferer_CheckDisconnected = "System_CheckWorldEnergy";
            Method_CEnergyTransferer_UpdateGrid    = "UpdateEnergyMap";
            Field_CEnergyTransferer_LastCell       = "_EnergyRadius";
            Field_CEnergyTransferer_IsActive       = "_ReachableThisTick";
            Field_Building_HasEnergyConnection     = "_ConnectedToEnergy";
            Method_Building_RefreshEnergy          = "DetectIfHasEnergy";
            Method_LevelSys_IsCellPlayableForEnergy = "IsCellInBuildableLimit";
            Field_ZXLevelState_CachedCC            = "_CurrentCommandCenter";
            Method_ZXLevelState_RefreshCCCell      = "UpdateCommandCenterCell";
            Field_LevelSys_CurrentCC               = "_CurrentCommandCenter";
            Method_CSelectable_SetSelectedInternal = "UpdateSelector";
            Method_ZXCommand_OnFinishProgress      = "Update";
            Method_Command_OnComplete              = "OnFinish";
            Method_Command_ExecuteImpl             = "OnExecute";
            Method_ZXEntity_TransferUpgradeState   = "OnUpgradedTo";
            Method_CNeutralJoinable_Update         = "OnUpdate";
            Method_CLife_Update                    = "Entity_EventOnUpdate";
            Method_CLife_ApplyDamage               = "AddDamage";
            Method_CLife_ApplyDamage2Arg           = "AddFutureDamage";
            Method_CLife_UpdateSceneObjectParallel = "OnUpdateSceneObjectParallel";
            Method_CLife_IsShowAllMeters           = "get_DisplayAllLifeMeters";
            Method_CLife_SetShowAllMeters          = "set_DisplayAllLifeMeters";
            Field_CLife_EntityMeter                = "_OLifeMeter";
            Field_OEntityMeter_Entity              = "_Entity";
            Method_LevelState_RecordEntityDead     = "AddEntityDead";
            Field_ZXBehaviour_PickRoamingCell      = "GetRandomRoamingPosition";
            Field_ZXBehaviour_AttackCCCheck        = "UnitShouldAttackCommandCenter";
            Field_ZXBehaviour_SetInfectedDestiny   = "GetClosestCommandCenterPosition";
            Field_ZXBehaviour_SetInfectedDestiny2  = "GetCommandCenterPosition";
            Field_ZXBehaviour_TargetCurrentCC      = "GetCommandCenterAsTarget";
            Method_ZXBehaviour_FindBuildingOrCC    = "GetNearestBuilding";
            Method_ZXBehaviour_FindEnabledBldgOrCC = "GetNearestEnabledBuilding";

            // 20. Phase 4 M2 & M3 Multi-Faction Economy
            Field_LevelState_ResourceStorage       = "_TotalResourcesStorage";
            Field_LevelState_FoodSupply            = "_TotalFood";
            Field_LevelState_WorkersSupply         = "_TotalWorkers";
            Field_LevelState_EnergySupply          = "_TotalEnergy";
            Field_LevelState_FoodNeeded            = "_FoodUsed";
            Field_LevelState_WorkersNeeded         = "_WorkersUsed";
            Field_LevelState_EnergyNeeded          = "_EnergyUsed";
            Field_LevelState_Colonists             = "_Colonists";
            Field_LevelState_GoldByCC              = "_GoldGeneratedByCommandCenter";
            Field_LevelState_TotalStock            = "_ResourcesStorageUsed";
            Method_LevelState_Recalculate          = "UpdateResourcesStats";
            Method_LevelState_8hStep               = "OnCommandCenterGoldGenerated";
            Method_LevelState_SetEnhancerBuildings = "set_CurrentEnhancerBuildings";
            Method_LevelState_GetEnhancerBuildings = "get_CurrentEnhancerBuildings";
            Method_LevelState_AddWoodWithMarket    = "AddWood";
            Method_LevelState_AddStoneWithMarket   = "AddStone";
            Method_LevelState_AddIronWithMarket    = "AddIron";
            Method_LevelState_AddOilWithMarket     = "AddOil";
            Method_LevelState_AddGoldDirect        = "AddGold";
            Method_LevelState_AddCost              = "AddResources";
            Method_LevelState_ConsumeCost          = "PayResources";
            Method_LevelState_AddOnlyOneExecuted   = "SetCommandExecutedForThisLevel";
            Method_LevelState_HasOnlyOneExecuted   = "IsCommandExecutedInThisLevel";
            Method_LevelState_GetSellFactorWood    = "get_SellWoodPrice";
            Method_LevelState_GetSellFactorStone   = "get_SellStonePrice";
            Method_LevelState_GetSellFactorIron    = "get_SellIronPrice";
            Method_LevelState_GetSellFactorOil     = "get_SellOilPrice";
            Method_ZXGame_GetEntityName            = "GetParamsFromEntityType";
            Method_CResourceGenerator_Update       = "Entity_EventOnUpdate";
            Method_PickableItem_Pick               = "TakeBy";
            Method_ZXCommand_GetCost               = "GetResourcesCost";
            Method_ZXCommand_NotEnoughResourcesMsg = "get_MessageNotEnabled_NotEnoughResources";
            Method_ZXResourcesCost_ForEntityType   = "FromEntityType";
            Method_ZXResourcesCost_ForEntity       = "FromEntity";
            Method_ZXCommand_CancelRefund          = "OnCancel";
            Method_ZXCommand_CancelProgress        = "Cancel";
            Method_ZXMayor_LoadAll                 = "LoadAll";
            Method_ZXCampaign_GetAll               = "get_All";
            Method_ZXCampaign_LoadAll              = "LoadAll";
            Field_ZXEntity_CachedMinimapColor      = "_MiniMapColor";
            Field_ZXEntity_BaseMinimapColor        = "_MiniMapColorDefaultValue";
            Field_Building_ResourceCost            = "_Resources";

            // 21. Phase 4 M4 Multi-Base & Spawners
            Method_LevelEvent_PickGenerators       = "GetGenerators";
            Method_LevelEvent_Trigger              = "Trigger";
            Method_LevelEvent_BuildEntityCounts    = "GetEntitiesToGenerate";
            Method_LevelEvent_BuildMessage         = "GetMessage";
            Method_LevelEvent_Notify               = "Notify";
            Method_CUnitGenerator_Update           = "Entity_EventOnUpdate";
            Method_CUnitGenerator_AddRequest       = "AddGenerationRequest";
            Field_CUnitGenerator_SpawnBuffer       = "_EntitiesToAddScene";
            Method_GenerationRequest_GetTemplate   = "get_Template";
            Method_GenerationRequest_SetTemplate   = "set_Template";
            Method_CInfectionNest_OnUpdate         = "OnUpdate";
            Method_CInfectionNest_GenerateUnits    = "GenerateInfectedUnits";
            Method_CInfectionNest_SpawnToScene     = "AddZombiesToScene";
            Method_CRotatingEngine_OnUpdate        = "OnUpdate";
            Method_CBird_StartFlight               = "StartFlight";
            Method_CBird_GetRandomHeight           = "GetRandomHeight";
            Method_Proyectile_Impact               = "Impact";
            Method_InfectedHole_GenerateInfected   = "GenerateInfected";
            Method_Locomotive_AddParticleSmoke     = "AddParticleSmoke";
            Method_Dwelling_GetColonistStartPos    = "get_ColonistStartPosition";
            Method_CMiniMapInfo_GetConfig          = "get_Configuration";
            Type_EntityTemplateCatalog             = "ZX.EntityTemplates";
            NestedType_Catalog_Buildings           = "Buildings";
            NestedType_Catalog_Zombies             = "Zombies";
            Method_Catalog_DoomNestLarge           = "get_DoomBuildingLarge";
            Method_Catalog_DoomNestMedium          = "get_DoomBuildingMedium";
            Method_Catalog_DoomNestSmall           = "get_DoomBuildingSmall";
            Method_Catalog_ZombieGiant             = "get_ZombieGiant";
            Method_Catalog_ZombieMutant            = "get_ZombieMutant";
            Method_Catalog_ZombieStrongA           = "get_ZombieStrongA";
            Method_Catalog_ZombieVenom             = "get_ZombieVenom";
            Method_Catalog_ZombieHarpy             = "get_ZombieHarpy";

            // 22. Fog-of-War & Watcher Cadence
            Method_ZXBehaviour_WatchIntervalGate   = "WatchForEnemies";
            Field_CMapWatcher_WatchRange           = "_WatchRange";
            Method_CInvisibleWhenNotWatched_UpdateOpacity = "SetVisibility";
            Method_CInvisibleWhenNotWatched_OnUpdate      = "Entity_EventOnUpdate";
            Field_MapLayers_FogEnabled             = "_FogEnabled";
            Method_MapLayers_RevealCellRadius      = "UpdateEntityWatch";
            Method_MapLayers_IsExploredPoint       = "IsCellExplored";
            Method_MapLayers_IsWatchedPoint        = "IsCellWatched";
            Method_MapLayers_IsNearExplored        = "IsAnyCellExplored";

            // 23. Multi-Faction Economy/Energy/UI & Pickable Isolation
            Method_SystemForBuildings_RefreshEnergyDisable = "UpdateBuildings";
            Method_ZXComponent_OnEnabledChanged    = "OnEnabledChanged";
            Field_PickableItem_AlreadyPicked       = "_Taken";
            Field_LevelSys_IsLoadingSave           = "DrawingMiniMap";
            Method_LevelSys_UpdateArmyUnitPortraits = "UpdateArmyButtons";
            Field_LevelSys_ArmyUnitSlots           = "_LArmyUnits";
            Method_ZXEntity_GetPortraitImage       = "GetPortraitImage";
            Method_CInfected_ApplyInfection        = "ApplyOnEntity";
            Method_CCommandable_ClearQueue         = "CancellAllCommandsQueued";
            Method_CCommandable_BuildAvailableCmds = "UpdateAvailableCommandsFor";
            Field_CCommandable_StaticCmdCache      = "DicCommandsPerEntity";
            Method_SystemBuilder_NotifyEntityComplete   = "NotifyEntityBuilt";
            Method_SystemBuilder_NotifyResearchComplete = "NotifyResearchComplete";

            // 24. Stage 5 Zombie Dormancy
            Field_CLife_CurrentLife                = "_Life";
            Field_CLife_PendingDelta               = "_LifeOffset";
            Field_BData_OwnerEntity                = "_This";
            Field_CMovable_TargetPosition          = "_TargetPosition";
            Method_ZXEntity_GetWatcher             = "get_CEntityWatcher";

            // 25. Custom Level & Workshop Serialization
            Method_ZXFileInfo_Read                 = "FromFile";
            Method_ZXFile_Read                     = "LoadFromFile";
            Method_ZXFile_Write                    = "SaveToFile";

            // 26. Co-op Extended Tech Tree
            Method_ZXGame_InitCommands             = "LoadGameDefinitions";
            Field_ZXGame_Language                  = "Language";
            Method_ZXCommand_LoadParams            = "ReadParams";
            Method_ZXCommand_SetDefaultParams      = "set_Params";
            Method_ZXCommand_RefreshCostCache      = "UpdateCommandResourcesCost";
            Method_ZXCommand_CheckPerTickProd      = "CheckResourcesSupplyRequisitesForCreating";
            Method_ZXCommand_PerformEffect         = "PerformEffect";
            Method_ZXCommand_GetProgressText       = "GetProgressDescription";
            Method_CMovable_ComputeSpeed           = "GetCurrentSpeed";
            Method_Train_ReserveUpkeep             = "ReserveSupplies";
            Method_Train_ReleaseUpkeep             = "ReleaseSupplies";
            Field_LevelState_NeedsRecalculate      = "_EnableUpdateResourceStats";

            // 27. Multi-Faction Ally Alerts
            Method_SystemBuilder_NotifyBuildingInfected = "NotifyBuildingInfected";
            Method_SystemBuilder_NotifyEntityAttacked   = "NotifyEntityAttacked";
            Method_MapLayers_PaintEntityMinimap         = "UpdateEntityMinimap";

            // 28. Late-Game Swarm Algorithmic Optimization Suite
            Method_CMovable_OnUpdate               = "OnUpdate";
            Method_CMovable_StartUpdatePhysics     = "OnStartUpdatePhysics";
            Method_CMovable_StepAngle              = "UpdateAngle";
            Method_CMovable_CheckDiagCorner        = "CheckDiagonalMovement";
            Method_CMovable_GetCellPoint           = "GetPositionWithPathfindingMargin";
            Field_CMovable_CellFootprintSize       = "_CellSizeForPathfinding";
            Field_CMovable_BellFactor              = "_BellMovingFactor";
            Field_CMovable_MovementMode            = "_MovementMode";
            Field_CMovable_AppliedMass             = "_CurrentMass";
            Field_CMovable_BaseMass                = "_MassNormal";
            Field_CMovable_PopWaypointNextTick     = "_RemoveFirstPathCell";
            Field_CMovable_Enable                  = "_Enable";
            Field_CMovable_FastCornerGuard         = "_CheckDiagonalMovements";
            Field_CMovable_CurrentSpeed            = "_CurrentSpeed";
            Method_ZXEntity_GetSprite              = "get_CSprite";
            Method_CSprite_CheckPulled             = "CheckIfIsBeingPulled";
            Field_CSprite_CurrentAnim              = "_CurrentAnimation";
            Field_CSprite_AnimProgress             = "_CurrentFactorFrame";
            Method_SpriteAnim_GetProgress          = "GetFactorFrame";
            Method_ZXEntity_CanAttackTarget        = "IsEntityInAttackRange";
            Method_CUnitGenerator_OnUpdate         = "Entity_EventOnUpdate";
            Method_ZXLevelEvent_Trigger            = "Trigger";

            // 30. Stage C Save/Load Precision & Target Normalization
            Field_CEntityWatcher_TargetId          = "_IDNearestEntityEnemy";
            Field_BData_ActionTarget               = "ActionTarget";
            Field_ZXCommandTarget_EntityRef        = "EntityRef";

            // 31. Campaign Hub (Out-of-Match Co-op Sync)
            Method_ZXGame_ExitLevelToCampaign      = "ShowCampaignDashboard";
            Method_ZXGame_PlayTextClip             = "ShowTextClip";
            Method_ZXGame_PlayVideo                = "ShowVideo";
            Method_ZXGame_ShowCampaignCompleted    = "ShowCreditsScreen";
            Method_CampaignSys_OnLoadComplete      = "ShowScene";
            Method_CampaignSys_SetSection          = "UpdateSection";
            Method_CampaignSys_OpenGameMenu        = "ShowGameMenu";
            Method_CampaignSys_ShowDifficultyDlg   = "ChangeDifficulty";
            Method_CampaignSys_ShowHeroChooseDlg   = "CheckHeroSelection";
            Method_CampaignSys_ShowNewsDlg         = "ShowGameNews";
            Method_CampaignSys_ShowMissionEndStats = "ShowEndMissionWindow";
            Method_CampaignSys_ShowMissionInLevelDlg = "ShowMissionInfoWindow";
            Method_CampaignSys_ShowCampaignScoreDlg = "ShowCampaignStatsWindow";
            Method_CampaignSys_RefreshResearchTree = "UpdateTreeResearch";
            Method_CampaignSys_RefreshHeroPanel    = "LoadPageHero";
            Method_CampaignSys_RefreshHeroPerks    = "UpdatePageHero";
            Method_CampaignSys_OnMissionClicked    = "OMission_MouseLeftDown";
            Method_CampaignSys_PanToWorldPoint     = "PlaceCameraOnWorldMap";
            Method_CampaignSys_OpenMissionWindow   = "CreateMissionInfoWindow";
            Method_CampaignSys_InitWorldMap        = "LoadPageMissions";
            Field_CampaignSys_CurrentSection       = "_CurrentSection";
            Field_CampaignSys_InputEnabled         = "_AllowInteraction";
            Field_CampaignSys_WorldMapObj          = "_OMissionSection";
            Field_CampaignSys_WorldMapZoom         = "_CameraScalingTarget";
            Field_CampaignSys_TechTreeCtrl         = "_OTreeResearch";
            Field_CampaignSys_HeroPanelObj         = "_OHeroSection";
            Field_CampaignSys_RootHudObj           = "_ODashboard";
            Field_CampaignSys_MissionObjList       = "_OMissions";
            Field_CampaignSys_HudStripObj          = "_ORowContent";
            Method_CampaignState_UnlockRefresh     = "UpdateAvailableMissions";
            Method_CampaignState_EntitiesRefresh   = "UpdateAvailableEntities";
            Method_CampaignState_BuyResearch       = "UnlockResearch";
            Method_CampaignState_RefundResearch    = "UndoUnlockResearch";
            Method_CampaignState_BuyHeroPerk       = "UnlockPerk";
            Method_CampaignState_RefundHeroPerk    = "UndoPerkTaken";
            Method_CampaignState_SetLastMission    = "set_LastMissionPlayed";
            Field_CustomCommandCategory_Current    = "Current";

            // 32. Universal Custom Level Scripts, Popups & Author SDK
            Method_ZXGame_GetCustomLevelString     = "GetCustomLevelString";
            Field_ZXGame_LastCustomStringsFile     = "_LastCustomLevelStringsFile";
            Method_LevelSys_ProcessLevelEvents     = "ProcessLevelEvents";
            Method_MsgBox_AskForOption             = "AskForOption";
            Method_MsgBox_ShowWindowMsg            = "ShowMessage";
            Method_MsgBox_GiveResources            = "GiveResources";
            Method_MsgBox_GiveBonusEntities        = "GiveBonusEntities";
            Method_MsgBox_GiveBonusTechs           = "GiveBonusTechnologies";
            Method_ZXWindow_Hide                   = "Hide";
            Method_ZXWindow_Show                   = "Show";
            Method_ZXScript_Execute                = "Execute";
            Field_ZXScript_Current                 = "Current";
            Method_ZXAction_Execute                = "Execute";
            Method_ZXAction_OnExecute              = "OnExecute";
            Method_ZXAction_ToOptionString         = "ToOptionString";
            Method_ZXAction_GetParentData          = "GetParentData";
            Method_ZXCompiler_ExecuteCode          = "ExecuteCode";
            Method_ZXCompiler_EvaluateCondition    = "EvaluateCondition";
            Method_ZXCompiler_ProcessText          = "ProcessText";
            Method_ResourcesPack_AddToColony       = "AddToColony";
            Method_EntityBonusPack_AddToColony     = "AddToColony";

            // TABModLoader v1.1.4..v1.1.6 retained the legacy Vanilla energy flood-fill naming
            // on SysMiniMapUpdater / CEnergyTransferer before v1.1.7+ rewrote RebuildReachability.
            if (!usesRewrittenEnergySystem)
            {
                Method_MapLayers_RebuildEnergyGrid     = "UpdateLayerEnergyFast";
                Field_MapLayers_EnergyFrontier         = "_PendingCellsEnergy";
                Field_MapLayers_EnergySources          = "_AvailableEnergyDistributors";
                Field_MapLayers_EnergyLastIdx          = "_LastEnergyDistributorIndex";
                Field_MapLayers_EnergyInitDone         = "_RemoveDisconectedCellsEnergy";
                Field_CEnergyTransferer_LastCell       = "_LastCell";
                Field_CEnergyTransferer_IsActive       = "_EnergyEnabled";
            }
        }
    }
}
