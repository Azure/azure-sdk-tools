// Module for assigning storage permissions to an identity
// This module is designed to be deployed to the resource group containing the storage account

param storageAccountName string
param principalId string
param principalType string = 'ServicePrincipal'

// Reference to existing storage account
resource storageAccount 'Microsoft.Storage/storageAccounts@2023-01-01' existing = {
  name: storageAccountName
}

// Grant Storage Blob Data Reader role
resource storageBlobDataReaderRoleAssignment 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(storageAccount.id, principalId, 'StorageBlobDataReader')
  scope: storageAccount
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '2a2b9908-6ea1-4ae2-8e65-a410df84e7d1') // Storage Blob Data Reader
    principalId: principalId
    principalType: principalType
  }
}

output storageAccountId string = storageAccount.id
