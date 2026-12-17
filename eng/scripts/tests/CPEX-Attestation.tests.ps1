Import-Module Pester

Set-StrictMode -Version 3

# --------------------- Get Triages ---------------------
Describe "Get-TriagesForCPEXAttestation" {
    BeforeAll {
        . (Join-Path $PSScriptRoot "../../common/scripts/Helpers/DevOps-WorkItem-Helpers.ps1")

        Set-Variable -Name CapturedFields -Scope Script -Value $null
        Set-Variable -Name CapturedWiql   -Scope Script -Value $null

        Mock -CommandName Invoke-RestMethod -MockWith {}
    }

    Context 'builds the correct WIQL and field list' {
        BeforeEach {  
            $script:CapturedFields = $null
            $script:CapturedWiql   = $null

            Mock -CommandName Invoke-Query -MockWith {
                param($fields, $wiql, $output)

                $script:CapturedFields = $fields
                $script:CapturedWiql   = $wiql
                
                $workItems = @()
                $workItems += @{
                        id = 1234
                        fields = @{
                            'Custom.ProductServiceTreeID'             = '12345-1232134-1232134'
                            'Custom.ProductType'                      = 'Feature'
                            'Custom.ProductLifecycle'                 = 'Public Preview'
                            'Custom.DataScope'                        = 'yes'
                            'Custom.MgmtScope'                        = 'yes'
                            'Custom.DataplaneAttestationStatus'       = 'Pending'
                            'Custom.ManagementPlaneAttestationStatus' = 'Pending'
                            'Custom.ProductName'                      = 'Contoso Service'
                        }
                    }
                $workItems += @{}
                return $workItems
            } -Verifiable
        }

        It 'calls Invoke-Query exactly once' {
            $result = Get-TriagesForCPEXAttestation

            Assert-MockCalled Invoke-Query -Exactly 1
            $result | should -Not -BeNullOrEmpty
            $result.Count | Should -Be 2
            $result[0].id | Should -Be 1234
        }

        It 'builds the expected field list' {
            $null = Get-TriagesForCPEXAttestation

            $expectedFields = @(
                'Custom.ProductServiceTreeID',
                'Custom.ProductType',
                'Custom.ProductLifecycle',
                'Custom.DataScope',
                'Custom.MgmtScope',
                'Custom.DataplaneAttestationStatus',
                'Custom.ManagementPlaneAttestationStatus',
                'Custom.ProductName'
            )

            foreach($field in $expectedFields) {
                $script:CapturedFields | Should -Contain $field
            }
        }

        It 'assembles WIQL with correct work item type, attestation status, tag exclusions, etc' {
            $null = Get-TriagesForCPEXAttestation
            $wiql = $script:CapturedWiql
            
            # Normalize whitespace to make matching resilient
            $norm = ($wiql -replace '\s+', ' ').Trim()

            # Work item type is Triage
            $norm | Should -Match "\[System\.WorkItemType\]\s*=\s*'Triage'"

            # Pending Status for either dataplane or management plane
            $norm | Should -Match "\[Custom\.DataplaneAttestationStatus\]\s*IN\s*\(''\s*,\s*'Pending'\)"
            $norm | Should -Match "\[Custom\.ManagementPlaneAttestationStatus\]\s*IN\s*\(''\s*,\s*'Pending'\)"

            # Tag Exclusions
            $norm | Should -Match "\[System\.Tags\]\s*NOT\s*CONTAINS\s*'Release Planner App Test'"
            $norm | Should -Match "NOT\s*CONTAINS\s*'non-APEX tracking'"
            $norm | Should -Match "NOT\s*CONTAINS\s*'APEX out of scope'"

            # Required non-empty fields
            $norm | Should -Match "\[Custom\.ProductServiceTreeID\]\s*<>\s*''"
            $norm | Should -Match "\[Custom\.ProductLifecycle\]\s*<>\s*''"

            # ProductType filter
            $norm | Should -Match "\[Custom\.ProductType\]\s*IN\s*\('Feature'\s*,\s*'Offering'\s*,\s*'Sku'\)"
        }
    }

    Context 'returns empty when no triage work items found' {
        BeforeEach {
            Mock -CommandName Invoke-Query -MockWith {
                param($fields, $wiql, $output)
                @()
            } -Verifiable    
        }

        It 'returns an empty array' {
            $result = Get-TriagesForCPEXAttestation
            Assert-MockCalled Invoke-Query -Exactly 1
            $result | Should -BeNullOrEmpty
        }
    }
}

# --------------------- Get Release Plans ---------------------
Describe "Get-ReleasePlansForCPEXAttestation" {
    BeforeAll {
        . (Join-Path $PSScriptRoot "../../common/scripts/Helpers/DevOps-WorkItem-Helpers.ps1")

        Set-Variable -Name CapturedFields -Scope Script -Value $null
        Set-Variable -Name CapturedWiql   -Scope Script -Value $null

        Mock -CommandName Invoke-RestMethod -MockWith {}
    }

    Context 'builds the correct WIQL and field list' {
        BeforeEach {  
            $script:CapturedFields = $null
            $script:CapturedWiql   = $null

            Mock -CommandName Invoke-Query -MockWith {
                param($fields, $wiql, $output)

                $script:CapturedFields = $fields
                $script:CapturedWiql   = $wiql
                
                $workItems = @()
                $workItems += @{
                        id = 1234
                        fields = @{
                            'Custom.ProductServiceTreeID'             = '12345-1232134-1232134'
                            'Custom.ProductType'                      = 'Feature'
                            'Custom.ReleasePlanType'                  = 'GA'
                            'Custom.DataScope'                        = 'yes'
                            'Custom.MgmtScope'                        = 'no'
                            'Custom.ProductName'                      = 'Contoso Service'
                        }
                    }
                $workItems += @{}
                return $workItems
            } -Verifiable
        }

        It 'calls Invoke-Query exactly once' {
            $result = Get-ReleasePlansForCPEXAttestation

            Assert-MockCalled Invoke-Query -Exactly 1
            $result | should -Not -BeNullOrEmpty
            $result.Count | Should -Be 2
            $result[0].id | Should -Be 1234
        }

        It 'builds the expected field list' {
            $null = Get-ReleasePlansForCPEXAttestation

            $expectedFields = @(
                'Custom.ProductServiceTreeID',
                'Custom.ProductType',
                'Custom.ReleasePlanType',
                'Custom.DataScope',
                'Custom.MgmtScope',
                'Custom.ProductName'
            )

            foreach($field in $expectedFields) {
                $script:CapturedFields | Should -Contain $field
            }
        }

        It 'assembles WIQL with correct work item type, completion status, attestation status, tag exclusions, etc' {
            $null = Get-ReleasePlansForCPEXAttestation
            $wiql = $script:CapturedWiql
            
            # Normalize whitespace to make matching resilient
            $norm = ($wiql -replace '\s+', ' ').Trim()

            # Work item type is Release Plan
            $norm | Should -Match "\[System\.WorkItemType\]\s*=\s*'Release Plan'"

            # Release Plan is in Finished State
            $norm | Should -Match "\[System\.State\]\s*=\s*'Finished'"

            # Pending Status
            $norm | Should -Match "\[Custom\.AttestationStatus\]\s*IN\s*\(''\s*,\s*'Pending'\)"

            # Tag Exclusions
            $norm | Should -Match "\[System\.Tags\]\s*NOT\s*CONTAINS\s*'Release Planner App Test'"
            $norm | Should -Match "NOT\s*CONTAINS\s*'non-APEX tracking'"
            $norm | Should -Match "NOT\s*CONTAINS\s*'APEX out of scope'"

            # Required non-empty fields
            $norm | Should -Match "\[Custom\.ProductServiceTreeID\]\s*<>\s*''"

            # Ensure we don't depend on fields no longer set for new Release Plans
            $norm | Should -Not -Match "\[Custom\.ProductLifecycle\]\s*<>\s*''"
            $norm | Should -Not -Match "\[Custom\.ProductType\]\s*IN\s*\('Feature'\s*,\s*'Offering'\s*,\s*'Sku'\)"
        }
    }

    Context 'returns empty when no release plan work items found' {
        BeforeEach {
            Mock -CommandName Invoke-Query -MockWith {
                param($fields, $wiql, $output)
                @()
            } -Verifiable    
        }

        It 'returns an empty array' {
            $result = Get-ReleasePlansForCPEXAttestation
            Assert-MockCalled Invoke-Query -Exactly 1
            $result | Should -BeNullOrEmpty
        }
    }
}

# --------------------- Update Attestation Status In Work Item ---------------------
Describe "Update-AttestationStatusInWorkItem" {
    BeforeAll {
        . (Join-Path $PSScriptRoot "../../common/scripts/Helpers/DevOps-WorkItem-Helpers.ps1")

        Set-Variable -Name CapturedId -Scope Script -Value $null
        Set-Variable -Name CapturedFields -Scope Script -Value $null

        Mock -CommandName Invoke-RestMethod -MockWith {}
    }

    BeforeEach {
        $script:FixedDate = [datetime]'2025-12-01T10:00:00Z'
        Mock -CommandName Get-Date -MockWith { $script:FixedDate }
        Mock -CommandName Write-Host -MockWith {}

        Mock -CommandName UpdateWorkItem {
            param(
                [int]    $id,
                [object] $fields,
                [string] $title,
                [string] $state,
                [string] $assignedTo,
                [bool]   $outputCommand
            )

            $script:CapturedId     = $id
            $script:CapturedFields = $fields
        
            @{
                id     = $id
                fields = @{}
            }
        } -Verifiable
    }
    
    It 'Successfully updates attestation status and sets attestation date for all field variants' -TestCases @(
        @{ fieldName = 'Custom.ManagementPlaneAttestationStatus'; expectedDateField = 'Custom.ManagementPlaneAttestationDate' }
        @{ fieldName = 'Custom.DataplaneAttestationStatus'      ; expectedDateField = 'Custom.DataplaneAttestationDate' }
        @{ fieldName = 'Custom.AttestationStatus'               ; expectedDateField = 'Custom.AttestationDate' }
    ) {
        param($fieldName, $expectedDateField)
        $workItemId = 1234
        $status     = 'Completed'

        $result = Update-AttestationStatusInWorkItem -workItemId $workItemId -fieldName $fieldName -status $status

        Assert-MockCalled UpdateWorkItem -Exactly 1
        $result | Should -BeTrue
        
        $id = $script:CapturedId
        $fields = $script:CapturedFields

        $id | Should -Be $workItemId
        $fields | Where-Object { $_ -like "*$fieldName=$status*" } | Should -Not -BeNullOrEmpty
        $fields | Where-Object { $_ -like "*$expectedDateField=$($script:FixedDate)*" } | Should -Not -BeNullOrEmpty
    }
}

# --------------------- Parse Triages  ---------------------
Describe 'Parse triages' {
    $triages = @(
        @{ 
            triage = @{ 
                fields = @{
                    "Custom.DataScope" = "Yes"
                    "Custom.MgmtScope" = "Yes"
                    "Custom.ProductLifecycle" = "Private Preview"
                    "Custom.DataplaneAttestationStatus" = "Pending"
                    "Custom.ManagementPlaneAttestationStatus" = "Pending"
                    "Custom.ProductServiceTreeID" = "123456789-09876541-23124981234"
                    "Custom.ProductType" = "Sku"
                    "Custom.ProductName" = "Product Name"
                }; 
                url = "Fake URL";
                id = "0"
            }; 
            expectation = @{
                kpiIds = @()
                productID = "123456789-09876541-23124981234"
                status = 3
                productType = "ProductSku"
                url = "Fake URL"
                productName = "Product Name"
                dataAttestationStatus = "Completed"
                mgmtAttestationStatus = "Completed"
            }
        },
        @{ 
            triage = @{ 
                fields = @{
                    "Custom.DataScope" = "Yes"
                    "Custom.MgmtScope" = "No"
                    "Custom.ProductLifecycle" = "In Dev"
                    "Custom.DataplaneAttestationStatus" = "Pending"
                    "Custom.ManagementPlaneAttestationStatus" = "Pending"
                    "Custom.ProductServiceTreeID" = "123456789-09876541-23124981234"
                    "Custom.ProductType" = "Offering"
                    "Custom.ProductName" = "Product Name"
                }; 
                url = "Fake URL";
                id = "0"
            }; 
            expectation = @{
                kpiIds = @(
                    "e0504da9-8897-41db-a75f-5027298ba410",
                    "84715402-4f3c-4dca-b330-f05206abaec5",
                    "210c095f-b3a2-4cf4-a899-eaab4c3ed958"
                )
                productID = "123456789-09876541-23124981234"
                status = 3
                productType = "Offering"
                url = "Fake URL"
                productName = "Product Name"
                dataAttestationStatus = "Completed"
                mgmtAttestationStatus = "Not applicable"
            }
        },
        @{ 
            triage = @{ 
                fields = @{
                    "Custom.DataScope" = "Yes"
                    "Custom.MgmtScope" = "No"
                    "Custom.ProductLifecycle" = "In Dev"
                    "Custom.DataplaneAttestationStatus" = "Not applicable"
                    "Custom.ManagementPlaneAttestationStatus" = "Pending"
                    "Custom.ProductServiceTreeID" = "123456789-09876541-23124981234"
                    "Custom.ProductType" = "Feature"
                    "Custom.ProductName" = "Product Name"
                }; 
                url = "Fake URL";
                id = "0"
            }; 
            expectation = @{
                kpiIds = @(
                    "e0504da9-8897-41db-a75f-5027298ba410",
                    "84715402-4f3c-4dca-b330-f05206abaec5",
                    "210c095f-b3a2-4cf4-a899-eaab4c3ed958"
                )
                productID = "123456789-09876541-23124981234"
                status = 3
                productType = "Feature"
                url = "Fake URL"
                productName = "Product Name"
                dataAttestationStatus = "Completed"
                mgmtAttestationStatus = "Not applicable"
            }
        },
        @{ 
            triage = @{ 
                fields = @{
                    "Custom.DataScope" = "No"
                    "Custom.MgmtScope" = "No"
                    "Custom.ProductLifecycle" = "GA"
                    "Custom.DataplaneAttestationStatus" = "Pending"
                    "Custom.ManagementPlaneAttestationStatus" = "Pending"
                    "Custom.ProductServiceTreeID" = "123456789-09876541-23124981234"
                    "Custom.ProductType" = "Sku"
                    "Custom.ProductName" = "Product Name"
                }; 
                url = "Fake URL";
                id = "0"
            }; 
            expectation = @{
                kpiIds = @(
                    "dfe9c112-416e-4e0a-8012-4a3a29807782",
                    "e0504da9-8897-41db-a75f-5027298ba410",
                    "ad70777b-a1f5-4d77-8926-5c466d7a214d",
                    "84715402-4f3c-4dca-b330-f05206abaec5",
                    "da768dff-8f90-4999-ad3a-adcd790911f3",
                    "210c095f-b3a2-4cf4-a899-eaab4c3ed958"
                )
                productID = "123456789-09876541-23124981234"
                status = 3
                productType = "ProductSku"
                url = "Fake URL"
                productName = "Product Name"
                dataAttestationStatus = "Not applicable"
                mgmtAttestationStatus = "Not applicable"
            }
        },
        @{ 
            triage = @{ 
                fields = @{
                    "Custom.DataScope" = "No"
                    "Custom.MgmtScope" = "No"
                    "Custom.ProductLifecycle" = "Public Preview"
                    "Custom.DataplaneAttestationStatus" = "Pending"
                    "Custom.ManagementPlaneAttestationStatus" = "Pending"
                    "Custom.ProductServiceTreeID" = "123456789-09876541-23124981234"
                    "Custom.ProductType" = "Feature"
                    "Custom.ProductName" = "Product Name"
                }; 
                url = "Fake URL";
                id = "0"
            }; 
            expectation = @{
                kpiIds = @(
                    "dfe9c112-416e-4e0a-8012-4a3a29807782",
                    "e0504da9-8897-41db-a75f-5027298ba410",
                    "ad70777b-a1f5-4d77-8926-5c466d7a214d",
                    "84715402-4f3c-4dca-b330-f05206abaec5",
                    "da768dff-8f90-4999-ad3a-adcd790911f3",
                    "210c095f-b3a2-4cf4-a899-eaab4c3ed958"
                )
                productID = "123456789-09876541-23124981234"
                status = 3
                productType = "Feature"
                url = "Fake URL"
                productName = "Product Name"
                dataAttestationStatus = "Not applicable"
                mgmtAttestationStatus = "Not applicable"
            }
        },
        @{ 
            triage = @{ 
                fields = @{
                    "Custom.DataScope" = "No"
                    "Custom.MgmtScope" = "No"
                    "Custom.ProductLifecycle" = "In Dev"
                    "Custom.DataplaneAttestationStatus" = "Pending"
                    "Custom.ManagementPlaneAttestationStatus" = "Pending"
                    "Custom.ProductServiceTreeID" = "123456789-09876541-23124981234"
                    "Custom.ProductType" = "Sku"
                    "Custom.ProductName" = "Product Name"
                }; 
                url = "Fake URL";
                id = "0"
            }; 
            expectation = @{
                kpiIds = @(
                    "dfe9c112-416e-4e0a-8012-4a3a29807782",
                    "e0504da9-8897-41db-a75f-5027298ba410",
                    "ad70777b-a1f5-4d77-8926-5c466d7a214d",
                    "84715402-4f3c-4dca-b330-f05206abaec5",
                    "da768dff-8f90-4999-ad3a-adcd790911f3",
                    "210c095f-b3a2-4cf4-a899-eaab4c3ed958"
                )
                productID = "123456789-09876541-23124981234"
                status = 3
                productType = "ProductSku"
                url = "Fake URL"
                productName = "Product Name"
                dataAttestationStatus = "Not applicable"
                mgmtAttestationStatus = "Not applicable"
            }
        },
        @{ 
            triage = @{ 
                fields = @{
                    "Custom.DataScope" = "No"
                    "Custom.MgmtScope" = "Yes"
                    "Custom.ProductLifecycle" = "In Dev"
                    "Custom.DataplaneAttestationStatus" = "Pending"
                    "Custom.ManagementPlaneAttestationStatus" = "Pending"
                    "Custom.ProductServiceTreeID" = "123456789-09876541-23124981234"
                    "Custom.ProductType" = "Feature"
                    "Custom.ProductName" = "Product Name"
                }; 
                url = "Fake URL";
                id = "0"
            }; 
            expectation = @{
                kpiIds = @(
                    "dfe9c112-416e-4e0a-8012-4a3a29807782",
                    "ad70777b-a1f5-4d77-8926-5c466d7a214d",
                    "da768dff-8f90-4999-ad3a-adcd790911f3"
                )
                productID = "123456789-09876541-23124981234"
                status = 3
                productType = "Feature"
                url = "Fake URL"
                productName = "Product Name"
                dataAttestationStatus = "Not applicable"
                mgmtAttestationStatus = "Completed"
            }
        },
        @{ 
            triage = @{ 
                fields = @{
                    "Custom.DataScope" = "No"
                    "Custom.MgmtScope" = "Yes"
                    "Custom.ProductLifecycle" = "Public Preview"
                    "Custom.DataplaneAttestationStatus" = "Pending"
                    "Custom.ManagementPlaneAttestationStatus" = "Pending"
                    "Custom.ProductServiceTreeID" = "123456789-09876541-23124981234"
                    "Custom.ProductType" = "Offering"
                    "Custom.ProductName" = "Product Name"
                }; 
                url = "Fake URL";
                id = "0"
            }; 
            expectation = @{
                kpiIds = @(
                    "dfe9c112-416e-4e0a-8012-4a3a29807782",
                    "ad70777b-a1f5-4d77-8926-5c466d7a214d",
                    "da768dff-8f90-4999-ad3a-adcd790911f3"
                )
                productID = "123456789-09876541-23124981234"
                status = 3
                productType = "Offering"
                url = "Fake URL"
                productName = "Product Name"
                dataAttestationStatus = "Not applicable"
                mgmtAttestationStatus = "Completed"
            }
        }
    )

    BeforeAll {
        . (Join-Path $PSScriptRoot "../../common/scripts/Helpers/DevOps-WorkItem-Helpers.ps1")

        Mock -CommandName Write-Host -MockWith {}
        Mock -CommandName Write-Error -MockWith {}
        Mock -CommandName Write-Warning -MockWith {}
        Mock -CommandName Invoke-RestMethod -MockWith {}
        Mock -CommandName Get-ReleasePlansForCPEXAttestation -MockWith { @() }
        Mock -CommandName Update-AttestationStatusInWorkItem -MockWith {} -Verifiable

        function AddAttestationEntry ($targetId, $actionItemId, $status, $targetType, $url, $productName) {}

        function SendEmailNotification {}
    }

    It 'Successfully parses a triage work item; adds to database; updates work item' -TestCases $triages {
        param($triage, $expectation)

        Mock -CommandName Get-TriagesForCPEXAttestation -MockWith { $triage } -Verifiable
        Mock -CommandName AddAttestationEntry -MockWith {} -Verifiable
        Mock -CommandName SendEmailNotification -MockWith {}
        
        & (Join-Path $PSScriptRoot '../Invoke-CPEX-Attestation-Automation.ps1') -AzureSDKEmailUri "FAKE-URI" -TableName "FAKE-TABLE-NAME"

        Should -Invoke -CommandName Get-TriagesForCPEXAttestation -Times 1 -Exactly

        Should -Invoke -CommandName AddAttestationEntry -Times ($expectation.kpiIds.Count + 1) -Exactly
        Should -Invoke -CommandName AddAttestationEntry -Times 1 -Exactly -ParameterFilter {
                $targetId -eq $expectation.productID -and
                $actionItemId -eq "ba2c80d5-b8be-465f-8948-283229082fd1" -and
                $status -eq 1 -and
                $targetType -eq $expectation.productType -and
                $url -eq $expectation.url -and 
                $productName -eq $expectation.productName
            }
        foreach ($kpiId in $expectation.kpiIds) {
            Should -Invoke -CommandName AddAttestationEntry -Times 1 -Exactly -ParameterFilter {
                $targetId -eq $expectation.productID -and
                $actionItemId -eq $kpiId -and
                $status -eq $expectation.status -and
                $targetType -ceq $expectation.productType -and
                $url -ceq $expectation.url -and 
                $productName -eq $expectation.productName
            }
        }

        Should -Invoke -CommandName Update-AttestationStatusInWorkItem -Times 2 -Exactly
        Should -Invoke -CommandName Update-AttestationStatusInWorkItem -Times 1 -Exactly -ParameterFilter {
            $workItemId -eq $triage.id -and
            $fieldName -ceq "Custom.ManagementPlaneAttestationStatus" -and
            $status -ceq $expectation.mgmtAttestationStatus
        }
        Should -Invoke -CommandName Update-AttestationStatusInWorkItem -Times 1 -Exactly -ParameterFilter {
            $workItemId -eq $triage.id -and
            $fieldName -ceq "Custom.DataplaneAttestationStatus" -and
            $status -ceq $expectation.dataAttestationStatus
        }
    }
}

# --------------------- Parse Release Plans  ---------------------
Describe 'Parse release plans' {
    $releasePlans = @(
        @{ 
            releasePlan = @{ 
                fields = @{
                    "Custom.DataScope" = "Yes"
                    "Custom.MgmtScope" = "No"
                    "Custom.ReleasePlanType" = "APEX Private Preview"
                    "Custom.ProductServiceTreeID" = "123456789-09876541-23124981234"
                    "Custom.ProductType" = "Feature"
                    "Custom.ProductName" = "Product Name"
                }; 
                url = "Fake URL";
                id = "0"
            }; 
            expectation = @{
                productID = "123456789-09876541-23124981234"
                kpiId = "dfe9c112-416e-4e0a-8012-4a3a29807782"
                status = 1
                productType = "Feature"
                url = "Fake URL"
                productName = "Product Name"
            }
        },
        @{ 
            releasePlan = @{ 
                fields = @{
                    "Custom.DataScope" = "No"
                    "Custom.MgmtScope" = "Yes"
                    "Custom.ReleasePlanType" = "Private Preview"
                    "Custom.ProductServiceTreeID" = "123456789-09876541-23124981234"
                    "Custom.ProductType" = "Sku"
                    "Custom.ProductName" = "Product Name"
                }; 
                url = "Fake URL";
                id = "0"
            }; 
            expectation = @{
                productID = "123456789-09876541-23124981234"
                kpiId = "e0504da9-8897-41db-a75f-5027298ba410"
                status = 1
                productType = "ProductSku"
                url = "Fake URL"
                productName = "Product Name"
            }
        },
        @{ 
            releasePlan = @{ 
                fields = @{
                    "Custom.DataScope" = "Yes"
                    "Custom.MgmtScope" = "No"
                    "Custom.ReleasePlanType" = "APEX Public Preview"
                    "Custom.ProductServiceTreeID" = "123456789-09876541-23124981234"
                    "Custom.ProductType" = "Sku"
                    "Custom.ProductName" = "Product Name"
                }; 
                url = "Fake URL";
                id = "0"
            }; 
            expectation = @{
                productID = "123456789-09876541-23124981234"
                kpiId = "ad70777b-a1f5-4d77-8926-5c466d7a214d"
                status = 1
                productType = "ProductSku"
                url = "Fake URL"
                productName = "Product Name"
            }
        },
        @{ 
            releasePlan = @{ 
                fields = @{
                    "Custom.DataScope" = "No"
                    "Custom.MgmtScope" = "Yes"
                    "Custom.ReleasePlanType" = " Public Preview"
                    "Custom.ProductServiceTreeID" = "123456789-09876541-23124981234"
                    "Custom.ProductType" = "Offering"
                    "Custom.ProductName" = "Product Name"
                }; 
                url = "Fake URL";
                id = "0"
            }; 
            expectation = @{
                productID = "123456789-09876541-23124981234"
                kpiId = "84715402-4f3c-4dca-b330-f05206abaec5"
                status = 1
                productType = "Offering"
                url = "Fake URL"
                productName = "Product Name"
            }
        },
        @{ 
            releasePlan = @{ 
                fields = @{
                    "Custom.DataScope" = "Yes"
                    "Custom.MgmtScope" = "No"
                    "Custom.ReleasePlanType" = "   GA  "
                    "Custom.ProductServiceTreeID" = "123456789-09876541-23124981234"
                    "Custom.ProductType" = "Sku"
                    "Custom.ProductName" = "Product Name"
                }; 
                url = "Fake URL";
                id = "0"
            }; 
            expectation = @{
                productID = "123456789-09876541-23124981234"
                kpiId = "da768dff-8f90-4999-ad3a-adcd790911f3"
                status = 1
                productType = "ProductSku"
                url = "Fake URL"
                productName = "Product Name"
            }
        },
        @{ 
            releasePlan = @{ 
                fields = @{
                    "Custom.DataScope" = "No"
                    "Custom.MgmtScope" = "Yes"
                    "Custom.ReleasePlanType" = "GA"
                    "Custom.ProductServiceTreeID" = "123456789-09876541-23124981234"
                    "Custom.ProductType" = "Feature"
                    "Custom.ProductName" = "Product Name"
                }; 
                url = "Fake URL";
                id = "0"
            }; 
            expectation = @{
                productID = "123456789-09876541-23124981234"
                kpiId = "210c095f-b3a2-4cf4-a899-eaab4c3ed958"
                status = 1
                productType = "Feature"
                url = "Fake URL"
                productName = "Product Name"
            }
        }
    )

    BeforeAll {
        . (Join-Path $PSScriptRoot "../../common/scripts/Helpers/DevOps-WorkItem-Helpers.ps1")

        Mock -CommandName Write-Host -MockWith {}
        Mock -CommandName Write-Error -MockWith {}
        Mock -CommandName Write-Warning -MockWith {}
        Mock -CommandName Invoke-RestMethod -MockWith {}
        Mock -CommandName Get-TriagesForCPEXAttestation -MockWith { @() }
        Mock -CommandName Update-AttestationStatusInWorkItem -MockWith {} -Verifiable

        function AddAttestationEntry ($targetId, $actionItemId, $status, $targetType, $url, $productName) {}

        function SendEmailNotification {}
    }

    It 'Successfully parses a release plan; adds to database; updates work item' -TestCases $releasePlans {
        param($releasePlan, $expectation)

        Mock -CommandName Get-ReleasePlansForCPEXAttestation -MockWith { $releasePlan } -Verifiable
        Mock -CommandName AddAttestationEntry -MockWith {} -Verifiable
        Mock -CommandName SendEmailNotification -MockWith {}
        
        & (Join-Path $PSScriptRoot '../Invoke-CPEX-Attestation-Automation.ps1') -AzureSDKEmailUri "FAKE-URI" -TableName "FAKE-TABLE-NAME"

        Should -Invoke -CommandName Get-ReleasePlansForCPEXAttestation -Times 1

        Should -Invoke -CommandName AddAttestationEntry -Times 1
        Should -Invoke -CommandName AddAttestationEntry -Times 1 -ParameterFilter {
            $targetId -eq $expectation.productID -and
            $actionItemId -eq $expectation.kpiId -and
            $status -eq $expectation.status -and
            $targetType -ceq $expectation.productType -and
            $url -ceq $expectation.url -and 
            $productName -eq $expectation.productName
        }

        Should -Invoke -CommandName Update-AttestationStatusInWorkItem -Times 1
        Should -Invoke -CommandName Update-AttestationStatusInWorkItem -Times 1 -ParameterFilter {
            $workItemId -eq $releasePlan.id -and
            $fieldName -ceq "Custom.AttestationStatus" -and
            $status -ceq "Completed"
        }
    }

    Context 'Release plan has a product ID but no product type' {
        BeforeEach {
            $releasePlanWithoutType = @{
                fields = @{
                    "Custom.DataScope" = "Yes"
                    "Custom.MgmtScope" = "No"
                    "Custom.ReleasePlanType" = "APEX Public Preview"
                    "Custom.ProductServiceTreeID" = "123456789-09876541-23124981234"
                    "Custom.ProductName" = "Product Name"
                };
                url = "Fake URL";
                id = "0"
            }

            Mock -CommandName Get-ReleasePlansForCPEXAttestation -MockWith { $releasePlanWithoutType }
            Mock -CommandName UpdateWorkItem -MockWith {}
            Mock -CommandName AddAttestationEntry -MockWith {}
            Mock -CommandName SendEmailNotification -MockWith {}
        }

        It 'uses the product type from the triage work item and saves it on the release plan' {
            Mock -CommandName Invoke-Query -MockWith { @{ fields = @{ "Custom.ProductType" = "Sku" } } }

            & (Join-Path $PSScriptRoot '../Invoke-CPEX-Attestation-Automation.ps1') -AzureSDKEmailUri "FAKE-URI" -TableName "FAKE-TABLE-NAME"

            Should -Invoke -CommandName Invoke-Query -Times 1 -Exactly -ParameterFilter {
                $wiql -match "\[System\.WorkItemType\] = 'Triage'" -and
                $wiql -match "\[Custom\.ProductServiceTreeID\] = '123456789-09876541-23124981234'"
            }
            Should -Invoke -CommandName UpdateWorkItem -Times 1 -Exactly -ParameterFilter {
                $id -eq "0" -and $fields -ceq '"Custom.ProductType=Sku"'
            }
            Should -Invoke -CommandName AddAttestationEntry -Times 1 -Exactly -ParameterFilter { $targetType -ceq "ProductSku" }
            Should -Invoke -CommandName Update-AttestationStatusInWorkItem -Times 1 -Exactly -ParameterFilter {
                $workItemId -eq "0" -and $status -ceq "Completed"
            }
        }

        It 'reports a clear error when the triage work item has no product type either' {
            Mock -CommandName Invoke-Query -MockWith { ,@() }

            & (Join-Path $PSScriptRoot '../Invoke-CPEX-Attestation-Automation.ps1') -AzureSDKEmailUri "FAKE-URI" -TableName "FAKE-TABLE-NAME"

            Should -Invoke -CommandName Write-Warning -Times 1 -Exactly -ParameterFilter { $Message -match "Set Product Type on the release plan" }
            Should -Invoke -CommandName UpdateWorkItem -Times 0 -Exactly
            Should -Invoke -CommandName AddAttestationEntry -Times 0 -Exactly
            Should -Invoke -CommandName Update-AttestationStatusInWorkItem -Times 0 -Exactly
        }
    }
}

# --------------------- Add Attestation Entry to Kusto Database ---------------------
Describe 'Add Attestation Entry to Kusto Database' {
    BeforeAll {
        function global:az {
            param([Parameter(ValueFromRemainingArguments = $true)] $RemainingArgs)
            return 'fake-access-token'
        }
    }

    AfterAll {
        Remove-Item -Path Function:\global:az -ErrorAction SilentlyContinue
    }

    It 'posts a valid JSON envelope and CSL when run with required params' {
        Mock -CommandName Invoke-RestMethod -MockWith {} -Verifiable
        Mock -CommandName Write-Host -MockWith {}

        $tableName    = 'TestKpiEvidenceStream'
        $actionItemId = '84715402-4f3c-4dca-b330-f05206abaec5'
        $targetId     = '11314123-2343-1232-2133-213412341344'
        $targetType   = 'ProductSku'
        $status       = 1
        $evidenceUrl  = 'https://dev.azure.com/azure-sdk/Release/_workitems/edit/42'
        
        & (Join-Path $PSScriptRoot '../Add-CPEX-Attestation-Entry.ps1') -TableName $tableName -ActionItemId $actionItemId -TargetId $targetId -TargetType $targetType -Status $status -EvidenceUrl $evidenceUrl

        Should -Invoke -CommandName Invoke-RestMethod -Times 1 -ParameterFilter {
            $Method -eq 'Post' -and
            $ContentType -eq 'application/json' -and
            $Uri -match '/v1/rest/mgmt$' -and
            $Headers.Authorization -like 'Bearer *' -and
            ($Body | ConvertFrom-Json).db -eq 'CPEX_Attestation_DB' -and
            ($Body | ConvertFrom-Json).csl -match ([regex]::Escape($tableName)) -and
            ($Body | ConvertFrom-Json).csl -match ('ActionItemId\s*=\s*"' + [regex]::Escape($actionItemId) + '"') -and
            ($Body | ConvertFrom-Json).csl -match ('TargetId\s*=\s*"' + [regex]::Escape($targetId) + '"') -and
            ($Body | ConvertFrom-Json).csl -match ('TargetType\s*=\s*"' + [regex]::Escape($targetType) + '"') -and
            ($Body | ConvertFrom-Json).csl -match ('Status\s*=\s*int\s*\(\s*' + [regex]::Escape($status.ToString()) + '\s*\)') -and
            ($Body | ConvertFrom-Json).csl -match ('EvidenceUrl\s*=\s*"' + [regex]::Escape($evidenceUrl) + '"') -and
            ($Body | ConvertFrom-Json).csl -match 'CreatedTime\s*=\s*datetime\s*\(\s*now\s*\)'
        }
    }

    It 'defaults TableName to ProdKpiEvidenceStream when TableName is not provided' {
        Mock -CommandName Invoke-RestMethod -MockWith {} -Verifiable
        Mock -CommandName Write-Host -MockWith {}

        $actionItemId = '84715402-4f3c-4dca-b330-f05206abaec5'
        $targetId     = '11314123-2343-1232-2133-213412341344'
        $targetType   = 'ProductSku'
        $status       = 1
        $evidenceUrl  = 'https://dev.azure.com/azure-sdk/Release/_workitems/edit/42'

        & (Join-Path $PSScriptRoot '../Add-CPEX-Attestation-Entry.ps1') -ActionItemId $actionItemId -TargetId $targetId -TargetType $targetType -Status $status -EvidenceUrl $evidenceUrl

        Should -Invoke -CommandName Invoke-RestMethod -Times 1 -ParameterFilter {
            ($Body | ConvertFrom-Json).csl -match ([regex]::Escape('ProdKpiEvidenceStream'))
        }
    }

    It 'fails when ActionItemId has whitespace or is not a supported KPI id' -TestCases @(
        @{ actionItemId = ' 84715402-4f3c-4dca-b330-f05206abaec5 ' },
        @{ actionItemId = '11111111-1111-1111-1111-111111111111' }
    ) {
        param($actionItemId)

        Mock -CommandName Invoke-RestMethod -MockWith {} -Verifiable

        $tableName   = 'TestKpiEvidenceStream'
        $targetId    = '11314123-2343-1232-2133-213412341344'
        $targetType  = 'ProductSku'
        $status      = 1
        $evidenceUrl = 'https://dev.azure.com/azure-sdk/Release/_workitems/edit/42'

        {
            & (Join-Path $PSScriptRoot '../Add-CPEX-Attestation-Entry.ps1') -TableName $tableName -ActionItemId $actionItemId -TargetId $targetId -TargetType $targetType -Status $status -EvidenceUrl $evidenceUrl -ErrorAction Stop
        } | Should -Throw "*Cannot validate argument on parameter 'ActionItemId'*"

        Should -Invoke -CommandName Invoke-RestMethod -Times 0
    }

    It 'fails when TargetId is not a valid GUID' -TestCases @(
        @{ targetId = 'a897717-c6ba-48b1-9a6d-a842272174f0' },
        @{ targetId = ' ea897717-c6ba-48b1-9a6d-a842272174f0 ' },
        @{ targetId = 'not-a-guid' }
    ) {
        param($targetId)

        Mock -CommandName Invoke-RestMethod -MockWith {} -Verifiable

        $tableName    = 'TestKpiEvidenceStream'
        $actionItemId = '84715402-4f3c-4dca-b330-f05206abaec5'
        $targetType   = 'ProductSku'
        $status       = 1
        $evidenceUrl  = 'https://dev.azure.com/azure-sdk/Release/_workitems/edit/42'

        {
            & (Join-Path $PSScriptRoot '../Add-CPEX-Attestation-Entry.ps1') -TableName $tableName -ActionItemId $actionItemId -TargetId $targetId -TargetType $targetType -Status $status -EvidenceUrl $evidenceUrl -ErrorAction Stop
        } | Should -Throw "*Cannot validate argument on parameter 'TargetId'*"

        Should -Invoke -CommandName Invoke-RestMethod -Times 0
    }

    It 'fails when Status is not one of 0, 1, or 3' -TestCases @(
        @{ status = -1 },
        @{ status = 2 },
        @{ status = 4 }
    ) {
        param($status)

        Mock -CommandName Invoke-RestMethod -MockWith {} -Verifiable

        $tableName    = 'TestKpiEvidenceStream'
        $actionItemId = '84715402-4f3c-4dca-b330-f05206abaec5'
        $targetId     = 'ea897717-c6ba-48b1-9a6d-a842272174f0'
        $targetType   = 'ProductSku'
        $evidenceUrl  = 'https://dev.azure.com/azure-sdk/Release/_workitems/edit/42'

        {
            & (Join-Path $PSScriptRoot '../Add-CPEX-Attestation-Entry.ps1') -TableName $tableName -ActionItemId $actionItemId -TargetId $targetId -TargetType $targetType -Status $status -EvidenceUrl $evidenceUrl -ErrorAction Stop
        } | Should -Throw "*Cannot validate argument on parameter 'Status'*"

        Should -Invoke -CommandName Invoke-RestMethod -Times 0
    }

    It 'fails when TargetType is not one of Service, Offering, ProductSku, or Feature' {
        Mock -CommandName Invoke-RestMethod -MockWith {} -Verifiable

        $tableName    = 'TestKpiEvidenceStream'
        $actionItemId = '84715402-4f3c-4dca-b330-f05206abaec5'
        $targetId     = 'ea897717-c6ba-48b1-9a6d-a842272174f0'
        $targetType   = 'Sku'
        $status       = 1
        $evidenceUrl  = 'https://dev.azure.com/azure-sdk/Release/_workitems/edit/42'

        {
            & (Join-Path $PSScriptRoot '../Add-CPEX-Attestation-Entry.ps1') -TableName $tableName -ActionItemId $actionItemId -TargetId $targetId -TargetType $targetType -Status $status -EvidenceUrl $evidenceUrl -ErrorAction Stop
        } | Should -Throw "*Cannot validate argument on parameter 'TargetType'*"

        Should -Invoke -CommandName Invoke-RestMethod -Times 0
    }

    It 'fails when TableName is not ProdKpiEvidenceStream or TestKpiEvidenceStream' {
        Mock -CommandName Invoke-RestMethod -MockWith {} -Verifiable

        $tableName    = 'FAKE-TABLE-NAME'
        $actionItemId = '84715402-4f3c-4dca-b330-f05206abaec5'
        $targetId     = 'ea897717-c6ba-48b1-9a6d-a842272174f0'
        $targetType   = 'ProductSku'
        $status       = 1
        $evidenceUrl  = 'https://dev.azure.com/azure-sdk/Release/_workitems/edit/42'

        {
            & (Join-Path $PSScriptRoot '../Add-CPEX-Attestation-Entry.ps1') -TableName $tableName -ActionItemId $actionItemId -TargetId $targetId -TargetType $targetType -Status $status -EvidenceUrl $evidenceUrl -ErrorAction Stop
        } | Should -Throw "*Cannot validate argument on parameter 'TableName'*"

        Should -Invoke -CommandName Invoke-RestMethod -Times 0
    }
}